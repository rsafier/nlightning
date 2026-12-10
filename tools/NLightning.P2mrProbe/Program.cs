using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using NBitcoin;

namespace NLightning.P2mrProbe;

using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Onchain.P2mr;
using Domain.Protocol.Constants;
using Infrastructure.Bitcoin;
using Infrastructure.Bitcoin.Crypto.Shrincs;
using Infrastructure.Bitcoin.P2mr;

/// <summary>
/// A single-address P2MR wallet for SHRINCSNET, the prototype post-quantum signet (docs/agents/P2MR_PQC_PLAN.md):
/// it generates a key set, derives its tb1z address, claims coins from the faucet, and builds, signs and broadcasts
/// P2MR spends through the explorer's REST API. A harness for the experimental library code, not product code.
/// </summary>
internal static partial class Program
{
    private const string DefaultDirectory = ".p2mr-probe";

    private static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 2 : 0;
        }

        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            var options = Options.Parse(args.AsSpan(1));
            var directory = Path.GetFullPath(options.Get("--dir") ?? DefaultDirectory);
            if (args[0] == "bench")
                return await BenchAsync(cancellation.Token);
            if (args[0].StartsWith("wallet-", StringComparison.Ordinal))
                return await WalletAsync(args[0], directory, options, cancellation.Token);

            // One counter journal for the whole process, bound to the SHRINCS service: no command can sign with
            // another store. The journal is made by init and never recreated: a missing one refuses stateful signing.
            await using var services = new ServiceCollection()
                                      .AddSingleton<IShrincsCounterStore>(
                                           new FileShrincsCounterStore(Path.Combine(directory, ProbeWallet.CounterFileName)))
                                      .AddP2mrServices().BuildServiceProvider();
            if (args[0] is "address" or "faucet" && File.Exists(Path.Combine(directory, RetiredFileName)))
                return Fail($"{directory} is retired: its key set must not receive again. Use the wallet-* commands.");

            using var client = new ShrincsNetClient(options.Get("--esplora"), options.Get("--faucet"));
            return args[0] switch
            {
                "init" => await InitAsync(directory, options, services, cancellation.Token),
                "address" => Address(directory, services),
                "faucet" => await FaucetAsync(directory, options, services, client, cancellation.Token),
                "status" => await StatusAsync(directory, services, client, cancellation.Token),
                "import" => await ImportAsync(directory, options, services, client, cancellation.Token),
                "scan" => await ScanAsync(directory, services, client, cancellation.Token),
                "send" => await SendAsync(directory, options, services, client, cancellation.Token),
                "txstatus" => await TxStatusAsync(options, client, cancellation.Token),
                _ => Fail($"Unknown command '{args[0]}'")
            };
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled.");
            return 130;
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or HttpRequestException
                                      or Domain.Exceptions.ShrincsStateException or FormatException)
        {
            Console.Error.WriteLine($"Error: {e.Message}");
            return 1;
        }
    }

    private static async Task<int> InitAsync(string directory, Options options, IServiceProvider services,
                                             CancellationToken ct)
    {
        // Experimental: the same switch the node's features use.
        ShrincsNetConstants.Register(options.Has("--allow-experimental"));
        var depth = byte.Parse(options.Get("--depth") ?? "32", CultureInfo.InvariantCulture);
        if (depth is < 1 or > 128)
            throw new ArgumentException("--depth is 1 to 128");

        Directory.CreateDirectory(directory);
        if (File.Exists(Path.Combine(directory, ProbeWallet.KeyFileName)))
            throw new InvalidOperationException("A key set exists in that directory: a key set is never replaced");

        // The journal is created exactly once, here, together with the keys it guards.
        FileShrincsCounterStore.Create(Path.Combine(directory, ProbeWallet.CounterFileName));
        var wallet = await ProbeWallet.CreateAsync(directory, depth, services.GetRequiredService<IShrincsService>(),
                                                   services.GetRequiredService<IP521SchnorrService>(),
                                                   services.GetRequiredService<IP2mrSigner>(), ct);
        Console.WriteLine($"Key set written to {Path.Combine(directory, ProbeWallet.KeyFileName)} (secret, never printed).");
        Console.WriteLine($"Each SHRINCS key signs {depth + 1} times statefully, then statelessly (5,777-byte signatures).");
        Console.WriteLine("Never copy this directory or restore it from a backup: the counter journal is the only record of");
        Console.WriteLine("which one-time keys are spent. If it is lost or damaged, send refuses unless --stateless.");
        Console.WriteLine($"Address: {wallet.Address}");
        return 0;
    }

    private static int Address(string directory, IServiceProvider services)
    {
        var wallet = ProbeWallet.Load(directory, services.GetRequiredService<IP2mrSigner>());
        Console.WriteLine(wallet.Address);
        return 0;
    }

    private static async Task<int> FaucetAsync(string directory, Options options, IServiceProvider services,
                                               ShrincsNetClient client, CancellationToken ct)
    {
        var wallet = ProbeWallet.Load(directory, services.GetRequiredService<IP2mrSigner>());
        var sats = long.Parse(options.Get("--sats") ?? "10000000", CultureInfo.InvariantCulture);
        Console.WriteLine($"Solving the faucet's proof of work for {wallet.Address} ...");
        var txId = await client.ClaimFaucetAsync(wallet.Address, sats, ct);
        Console.WriteLine($"Faucet paid {sats} sat in {txId}");
        return await ImportAsync(directory, txId, wallet, client, ct);
    }

    private static Task<int> ImportAsync(string directory, Options options, IServiceProvider services,
                                         ShrincsNetClient client, CancellationToken ct) =>
        ImportAsync(directory, options.Get("--txid") ?? throw new ArgumentException("--txid <id> is required"),
                    ProbeWallet.Load(directory, services.GetRequiredService<IP2mrSigner>()), client, ct);

    /// <summary>Records the outputs of a transaction that pay this wallet.</summary>
    private static async Task<int> ImportAsync(string directory, string txId, ProbeWallet wallet,
                                               ShrincsNetClient client, CancellationToken ct)
    {
        var transaction = await LoadTransactionAsync(txId, client, ct);
        var coins = ProbeCoins.Load(directory);
        var added = coins.AddOutputsOf(transaction, wallet.Tree.ScriptPubKey);
        coins.Save();
        Console.WriteLine($"Recorded {added} output(s) of {txId} that pay this wallet.");
        return 0;
    }

    private static async Task<int> ScanAsync(string directory, IServiceProvider services, ShrincsNetClient client,
                                             CancellationToken ct)
    {
        var wallet = ProbeWallet.Load(directory, services.GetRequiredService<IP2mrSigner>());
        var coins = ProbeCoins.Load(directory);
        var added = 0;
        foreach (var listed in await client.ScanAddressAsync(wallet.Address, ct))
            added += coins.AddOutputsOf(await LoadTransactionAsync(listed.TxId, client, ct), wallet.Tree.ScriptPubKey);
        coins.Save();
        Console.WriteLine($"The explorer's address index added {added} output(s).");
        return 0;
    }

    /// <summary>
    /// The explorer is not trusted with what we sign: a transaction it serves is used only if it hashes to the id
    /// asked for, and outputs are taken from the parsed transaction, never from a listing.
    /// </summary>
    private static async Task<Transaction> LoadTransactionAsync(string txId, ShrincsNetClient client,
                                                                CancellationToken ct)
    {
        var transaction = Transaction.Load(await client.GetTransactionAsync(txId, ct), Network.RegTest);
        if (!string.Equals(transaction.GetHash().ToString(), txId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The explorer's transaction {txId} does not match its id");

        return transaction;
    }

    private static async Task<int> StatusAsync(string directory, IServiceProvider services, ShrincsNetClient client,
                                               CancellationToken ct)
    {
        var wallet = ProbeWallet.Load(directory, services.GetRequiredService<IP2mrSigner>());
        var shrincs = services.GetRequiredService<IShrincsService>();
        Console.WriteLine($"Address:  {wallet.Address}");
        Console.WriteLine($"Tip:      {await client.GetTipHeightAsync(ct)}");
        Console.WriteLine($"Tripwire: {(await client.IsTripwireTrippedAsync(ct) ? "TRIPPED (the ecc leaf is dead)" : "not tripped")}");
        foreach (var (name, key) in new[] { ("shrincs", wallet.Shrincs), ("hybrid", wallet.Hybrid) })
        {
            var structure = shrincs.GetStructure(key.GetShrincsSecretKey());
            try
            {
                var next = await shrincs.PeekNextCounterAsync(key.GetShrincsSecretKey(), ct);
                Console.WriteLine($"Leaf {name,-8} next counter {next} of {structure.Capacity} "
                                + $"(next SHRINCS signature: {structure.SignatureLen(next)} bytes)");
            }
            catch (Domain.Exceptions.ShrincsStateException e)
            {
                Console.WriteLine($"Leaf {name,-8} NO COUNTER STATE, stateless signatures only: {e.Message}");
            }
        }

        var coins = ProbeCoins.Load(directory).Coins;
        foreach (var coin in coins)
        {
            var state = await client.IsSpentAsync(coin, ct)
                            ? "SPENT (run a send or remove it)"
                            : await client.IsConfirmedAsync(coin.TxId, ct) ? "confirmed" : "unconfirmed";
            Console.WriteLine($"  {coin.TxId}:{coin.Vout}  {coin.AmountSat} sat  {state}");
        }

        Console.WriteLine($"Balance:  {coins.Sum(c => c.AmountSat)} sat in {coins.Count} recorded output(s)");
        return 0;
    }

    private static async Task<int> SendAsync(string directory, Options options, IServiceProvider services,
                                             ShrincsNetClient client, CancellationToken ct)
    {
        var signer = services.GetRequiredService<IP2mrSigner>();
        var wallet = ProbeWallet.Load(directory, signer);
        var to = options.Get("--to") ?? throw new ArgumentException("--to <address> is required ('self' pays this wallet)");
        var sats = long.Parse(options.Get("--sats") ?? throw new ArgumentException("--sats <n> is required"),
                              CultureInfo.InvariantCulture);
        var leafName = options.Get("--leaf") ?? "shrincs";
        var destination = to == "self" ? wallet.Tree.ScriptPubKey : ParseAddress(to);

        // Largest first, as few inputs as cover the amount: every PQC input costs a one-time key.
        var known = ProbeCoins.Load(directory);
        var coins = new List<P2mrCoin>();
        foreach (var coin in known.Coins.OrderByDescending(c => c.AmountSat))
        {
            if (await client.IsSpentAsync(coin, ct))
                continue;
            if (!options.Has("--spend-unconfirmed") && !await client.IsConfirmedAsync(coin.TxId, ct))
                continue;

            coins.Add(await CheckedAsync(coin, wallet, client, ct));
            if (coins.Sum(c => c.AmountSat) >= sats + 50_000)
                break;
        }

        if (coins.Count == 0)
            throw new InvalidOperationException("No spendable output: claim from the faucet and wait for a block");

        var feeRate = options.Get("--fee-rate") is { } rate
                          ? decimal.Parse(rate, CultureInfo.InvariantCulture)
                          : await client.GetFeeRateAsync(ct);
        var builder = services.GetRequiredService<P2mrSpendBuilder>();
        var payments = new[] { new P2mrPayment(destination, sats) };
        var dryRun = options.Has("--dry-run");
        var spend = leafName switch
        {
            "shrincs" => await BuildPqcAsync(wallet.Shrincs),
            "hybrid" => await BuildPqcAsync(wallet.Hybrid),
            "ecc" when dryRun => throw new ArgumentException("--dry-run is for the shrincs and hybrid leaves"),
            "ecc" => builder.BuildEcc(wallet.Tree, wallet.Ecc, coins, payments, feeRate,
                                      await client.IsTripwireTrippedAsync(ct)),
            _ => throw new ArgumentException("--leaf is shrincs, hybrid or ecc")
        };

        Console.WriteLine($"Spending {coins.Count} input(s) through the {leafName} leaf: {spend.VirtualSize} vbytes, "
                        + $"fee {spend.FeeSat} sat, change {spend.ChangeSat} sat, "
                        + $"signature(s) of {string.Join(", ", spend.SignatureSizes)} bytes");
        if (dryRun)
        {
            Console.WriteLine("Dry run: nothing was signed and no one-time counter was claimed.");
            return 0;
        }

        var broadcast = await client.BroadcastAsync(spend.Transaction, ct);
        if (!string.Equals(broadcast, spend.TxId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"The explorer answered '{broadcast}', not the transaction id {spend.TxId}");

        // Our record follows what we broadcast: the inputs are gone, our own outputs (change, a self-payment) are new.
        known.Remove(coins);
        known.AddOutputsOf(Transaction.Load(spend.Transaction, Network.RegTest), wallet.Tree.ScriptPubKey);
        known.Save();
        Console.WriteLine($"Broadcast: {spend.TxId}");
        return 0;

        Task<P2mrSpendResult> BuildPqcAsync(P2mrPqcSigningKey key)
        {
            // --stateless never touches the journal: the explicit choice when the counter state is lost or in doubt.
            if (options.Has("--stateless"))
                return Task.FromResult(builder.BuildPqcStateless(wallet.Tree, key, coins, payments, feeRate));

            // --allow-stateless only falls back when the journal says the key is used up.
            var policy = options.Has("--allow-stateless") ? ShrincsExhaustionPolicy.Stateless : ShrincsExhaustionPolicy.Fail;
            return dryRun
                       ? builder.EstimatePqcAsync(wallet.Tree, key, coins, payments, feeRate, policy, ct)
                       : builder.BuildPqcAsync(wallet.Tree, key, coins, payments, feeRate, policy, ct);
        }
    }

    private static async Task<int> TxStatusAsync(Options options, ShrincsNetClient client, CancellationToken ct)
    {
        var txId = options.Get("--txid") ?? throw new ArgumentException("--txid <id> is required");
        Console.WriteLine($"{txId}: {await client.GetTransactionStatusAsync(txId, ct)}");
        return 0;
    }

    /// <summary>
    /// Times the experimental primitives on this machine: no network, and keys from fresh random seeds that are
    /// thrown away with their counter journal in a temporary directory. No real key is ever signed with here.
    /// </summary>
    private static async Task<int> BenchAsync(CancellationToken ct)
    {
        var scratch = Directory.CreateTempSubdirectory("p2mr-probe-bench-");
        try
        {
            var journal = FileShrincsCounterStore.Create(Path.Combine(scratch.FullName, "bench-counters.state"));
            await using var services = new ServiceCollection().AddSingleton<IShrincsCounterStore>(journal)
                                                              .AddP2mrServices().BuildServiceProvider();
            var shrincs = services.GetRequiredService<IShrincsService>();
            var p521 = services.GetRequiredService<IP521SchnorrService>();
            var message = new byte[32];
            foreach (var structure in new[]
                     {
                         ShrincsStructure.Unbalanced(32), ShrincsStructure.Balanced(8), ShrincsStructure.Balanced(12),
                         ShrincsStructure.Balanced(16)
                     })
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var (secretKey, publicKey) = shrincs.GenerateKey(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48),
                                                                 structure);
                var keygen = watch.Elapsed;
                await shrincs.RegisterKeyAsync(secretKey, ct);
                watch.Restart();
                var signature = await shrincs.SignStatefulAsync(secretKey, message, default, cancellationToken: ct);
                var sign = watch.Elapsed;
                watch.Restart();
                var valid = shrincs.Verify(message, signature.Signature, default, publicKey);
                Console.WriteLine($"SHRINCS {(structure.IsBalanced ? "balanced" : "unbalanced")} depth {structure.Depth,2}: "
                                + $"keygen {keygen.TotalMilliseconds,9:F1} ms, stateful sign {sign.TotalMilliseconds,9:F1} ms "
                                + $"({signature.Signature.Length} bytes), verify {watch.Elapsed.TotalMilliseconds:F2} ms ({valid})");
                if (structure.Depth != 32)
                    continue;

                watch.Restart();
                var stateless = shrincs.SignStateless(secretKey, message, default);
                sign = watch.Elapsed;
                watch.Restart();
                valid = shrincs.Verify(message, stateless, default, publicKey);
                Console.WriteLine($"SHRINCS stateless: sign {sign.TotalMilliseconds:F1} ms ({stateless.Length} bytes), "
                                + $"verify {watch.Elapsed.TotalMilliseconds:F2} ms ({valid})");
            }

            var p521Secret = p521.GenerateSecretKey();
            var p521Public = p521.GetPublicKey(p521Secret);
            var p521Watch = System.Diagnostics.Stopwatch.StartNew();
            byte[] p521Signature = [];
            for (var i = 0; i < 10; i++)
                p521Signature = p521.Sign(p521Secret, message);
            var p521Sign = p521Watch.Elapsed / 10;
            p521Watch.Restart();
            for (var i = 0; i < 10; i++)
                p521.Verify(p521Public, message, p521Signature);
            Console.WriteLine($"P-521 Schnorr: sign {p521Sign.TotalMilliseconds:F1} ms (includes a verification), "
                            + $"verify {(p521Watch.Elapsed / 10).TotalMilliseconds:F1} ms");
            return 0;
        }
        finally
        {
            scratch.Delete(true);
        }
    }

    /// <summary>A recorded output is spent only if the explorer's raw transaction still shows it as ours.</summary>
    private static async Task<P2mrCoin> CheckedAsync(P2mrCoin coin, ProbeWallet wallet, ShrincsNetClient client,
                                                     CancellationToken ct)
    {
        var transaction = await LoadTransactionAsync(coin.TxId, client, ct);
        if (coin.Vout >= transaction.Outputs.Count)
            throw new InvalidOperationException($"The output {coin.TxId}:{coin.Vout} does not exist");

        var output = transaction.Outputs[(int)coin.Vout];
        if (output.Value.Satoshi != coin.AmountSat
         || !output.ScriptPubKey.ToBytes().AsSpan().SequenceEqual(wallet.Tree.ScriptPubKey))
            throw new InvalidOperationException($"The output {coin.TxId}:{coin.Vout} is not ours as recorded");

        return coin;
    }

    private static byte[] ParseAddress(string address)
    {
        // NBitcoin refuses witness version 2, so P2MR addresses go through our own codec.
        if (P2mrAddress.TryDecode(address, out var hrp, out var root))
        {
            return hrp == ShrincsNetConstants.AddressHrp
                       ? P2mrScripts.ScriptPubKey(root)
                       : throw new ArgumentException($"'{address}' is not a signet address");
        }

        return BitcoinAddress.Create(address, NBitcoin.Bitcoin.Instance.Signet).ScriptPubKey.ToBytes();
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        PrintUsage();
        return 2;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            p2mr-probe: a single-address P2MR wallet for SHRINCSNET (experimental, test coins only)

            Commands:
              init --allow-experimental [--depth <n>]   generate a key set and its counter journal (n+1 one-time keys, default 32)
              address                                   print the tb1z address
              faucet [--sats <n>]                       claim test coins (solves the faucet's proof of work) and record them
              status                                    balance, outputs, SHRINCS counters, Tripwire
              import --txid <id>                        record the outputs of a transaction that pay this wallet
              scan                                      ask the explorer's address index for unknown outputs (slow)
              send --to <address|self> --sats <n> [--leaf shrincs|hybrid|ecc] [--fee-rate <sat/vB>]
                   [--spend-unconfirmed] [--allow-stateless] [--stateless] [--dry-run]
              txstatus --txid <id>                      where a transaction is
              bench                                     time SHRINCS and P-521 on this machine (no network)

            The hierarchical wallet (one seed, a new address per receive and per change; --wallet-dir, default
            ~/.nltg/shrincsnet-wallet, outside any repository; back up its 'seed' file only):
              wallet-init --allow-experimental          make the wallet: seed, counter journal, state
              wallet-receive [--no-ecc-leaf]            a new receive address, never printed twice
              wallet-faucet [--sats <n>]                claim test coins to a new receive address
              wallet-status [--offline]                 addresses with coins, balance, exposed outputs
              wallet-sync                               refresh outputs, send pending spends again
              wallet-send --to <address> (--sats <n> | --all) [--leaf shrincs|hybrid|ecc] [--stateless]
                   [--coins <txid:vout,...>] [--fee-rate <sat/vB>] [--spend-unconfirmed] [--dry-run]
              wallet-sweep [--kind exposed|stateless|all] [--dry-run]
                                                        move outputs to a new address through the SHRINCS leaf
              wallet-restore --allow-experimental --seed-file <file> [--gap-limit <n>]
                                                        rebuild from the seed into an empty --wallet-dir
              wallet-retire [--reason <text>]           mark --wallet-dir retired for good (after its seed was
                                                        restored elsewhere); it never opens again
              wallet-migrate-probe [--dry-run]          move the --dir probe wallet's coins here; run again after a
                                                        block to mark the probe directory retired

            Options for every command:
              --dir <directory>     the key and state directory (default ./.p2mr-probe); never copy or restore it
              --esplora <url>       the Esplora API (default https://mempool.shrincsnet.com/api)
              --faucet <url>        the faucet (default https://faucet.shrincsnet.com)
            """);
    }

    private sealed class Options
    {
        private static readonly HashSet<string> s_flags =
            ["--allow-experimental", "--spend-unconfirmed", "--allow-stateless", "--stateless", "--dry-run", "--all",
             "--no-ecc-leaf", "--offline"];

        private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

        public static Options Parse(ReadOnlySpan<string> args)
        {
            var options = new Options();
            for (var i = 0; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"Unexpected argument '{args[i]}'");
                if (s_flags.Contains(args[i]))
                    options._values[args[i]] = null;
                else if (i + 1 < args.Length)
                    options._values[args[i]] = args[++i];
                else
                    throw new ArgumentException($"{args[i]} needs a value");
            }

            return options;
        }

        public bool Has(string name) => _values.ContainsKey(name);

        public string? Get(string name) => _values.GetValueOrDefault(name);
    }
}