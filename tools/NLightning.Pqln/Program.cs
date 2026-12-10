using System.Globalization;

namespace NLightning.Pqln;

/// <summary>
/// Runs one experimental py-pqln compatible node. The options are those of <c>python3 -m pqln.node</c>, and
/// py-pqln's <c>pqln.cli</c> drives its control port.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is ["--claim-counters", var journal, var publicKey, var count])
            return await ClaimCountersAsync(journal, publicKey, int.Parse(count, CultureInfo.InvariantCulture));

        var options = new PqlnNodeOptions();
        try
        {
            for (var i = 0; i < args.Length; i++)
            {
                string Value() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} needs a value");
                switch (args[i])
                {
                    case "--datadir":
                        options.DataDirectory = Value();
                        break;
                    case "--network":
                        options.Network = Value();
                        break;
                    case "--bitcoin-datadir":
                        options.BitcoinDataDirectory = Value();
                        break;
                    case "--rpcport":
                        options.RpcPort = int.Parse(Value(), CultureInfo.InvariantCulture);
                        break;
                    case "--wallet":
                        options.Wallet = Value();
                        break;
                    case "--peer-port":
                        options.PeerPort = int.Parse(Value(), CultureInfo.InvariantCulture);
                        break;
                    case "--control-port":
                        options.ControlPort = int.Parse(Value(), CultureInfo.InvariantCulture);
                        break;
                    case "--feerate":
                        options.FeeRate = int.Parse(Value(), CultureInfo.InvariantCulture);
                        break;
                    case "--delay":
                        options.Delay = int.Parse(Value(), CultureInfo.InvariantCulture);
                        break;
                    case "--min-depth":
                        options.MinDepth = int.Parse(Value(), CultureInfo.InvariantCulture);
                        break;
                    case "--allow-ecc-close":
                        options.AllowEccClose = true;
                        break;
                    case "--poll":
                        options.Poll = TimeSpan.FromSeconds(double.Parse(Value(), CultureInfo.InvariantCulture));
                        break;
                    default:
                        throw new ArgumentException($"Unknown option {args[i]}");
                }
            }

            if (options.DataDirectory.Length == 0 || options.BitcoinDataDirectory.Length == 0 || options.Wallet.Length == 0
             || options.RpcPort == 0 || options.PeerPort == 0 || options.ControlPort == 0)
                throw new ArgumentException("--datadir, --bitcoin-datadir, --rpcport, --wallet, --peer-port and --control-port are required");
        }
        catch (Exception e) when (e is ArgumentException or FormatException)
        {
            Console.Error.WriteLine(e.Message);
            Console.Error.WriteLine("pqln: an EXPERIMENTAL py-pqln compatible node (SHRINCS over P2MR; regtest or SHRINCSNET test coins only)");
            Console.Error.WriteLine("  --datadir <dir> --network regtest|signet --bitcoin-datadir <dir> --rpcport <n> --wallet <name>");
            Console.Error.WriteLine("  --peer-port <n> --control-port <n> [--feerate 2] [--delay 6] [--min-depth 1] [--poll 1.0] [--allow-ecc-close]");
            return 2;
        }

        await using var node = new PqlnNode(options) { Logger = Console.WriteLine };
        node.Start();
        var stopped = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stopped.TrySetResult();
        };
        await stopped.Task;
        return 0;
    }

    /// <summary>
    /// A test hook: claims counters of one key from an existing journal, each for a fresh message, and prints them.
    /// Two of these at once must never print the same counter.
    /// </summary>
    private static async Task<int> ClaimCountersAsync(string journal, string publicKeyHex, int count)
    {
        var store = new Infrastructure.Bitcoin.Crypto.Shrincs.FileShrincsCounterStore(journal);
        var publicKey = Convert.FromHexString(publicKeyHex);
        for (var i = 0; i < count; i++)
        {
            var digest = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var counter = await store.ClaimAsync(publicKey, ulong.MaxValue, digest);
            Console.WriteLine(counter);
        }

        return 0;
    }
}