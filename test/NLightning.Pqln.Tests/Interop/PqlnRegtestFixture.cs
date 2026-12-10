using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace NLightning.Pqln.Tests.Interop;

/// <summary>
/// A P2MR regtest for the py-pqln interop tests: a bitcoind of the SHRINCSNET Bitcoin Core fork with P2MR active
/// from height 1, a real py-pqln node as a subprocess, and our peer in this process. Everything lives in one
/// temporary directory and on localhost. <c>scripts/run-pqln-interop.sh</c> prepares what it needs:
/// <c>PQLN_BITCOIN_DEV</c> (a checkout of <c>shrincsnet/bitcoin-dev</c> with <c>build/bin/bitcoind</c>) and
/// <c>PQLN_PY_PQLN</c> (a checkout of <c>ZeusLN/py-pqln</c>).
/// </summary>
public sealed class PqlnRegtestFixture : IAsyncLifetime
{
    public const int Delay = 6;
    private const int RpcPort = 29543;
    private const int P2PPort = 29544;
    private const int PyPeerPort = 29835;
    private const int PyControlPort = 29836;
    private const int OurPeerPort = 29845;
    private const int OurControlPort = 29846;
    private const string PyWallet = "py";
    private const string OurWallet = "nltg";

    private readonly List<Process> _processes = [];
    private readonly StringBuilder _ourLog = new();
    private Process? _py;
    private Task? _started;
    private string _bitcoinDev = string.Empty;
    private string _pyPqln = string.Empty;
    private BitcoinRpc? _miner;
    private string _minerAddress = string.Empty;

    public string Root { get; private set; } = string.Empty;
    public string ResultsPath => Path.Combine(Root, "pqln-interop-results.txt");
    internal PqlnNode Ours { get; private set; } = null!;
    internal BitcoinRpc Rpc { get; private set; } = null!;
    public string PyNodeId { get; private set; } = string.Empty;

    /// <summary>Nothing: an Explicit test that does not run must not need bitcoind. See <see cref="StartAsync"/>.</summary>
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    /// <summary>Starts the network at the first call; every test begins with it.</summary>
    public Task StartAsync() => _started ??= StartOnceAsync();

    private async Task StartOnceAsync()
    {
        _bitcoinDev = Environment.GetEnvironmentVariable("PQLN_BITCOIN_DEV")
                   ?? throw new InvalidOperationException("Set PQLN_BITCOIN_DEV (scripts/run-pqln-interop.sh does)");
        _pyPqln = Environment.GetEnvironmentVariable("PQLN_PY_PQLN")
               ?? throw new InvalidOperationException("Set PQLN_PY_PQLN (scripts/run-pqln-interop.sh does)");
        Root = Directory.CreateTempSubdirectory("nltg-pqln-").FullName;
        var bitcoinDir = Path.Combine(Root, "bitcoind");
        Directory.CreateDirectory(bitcoinDir);
        await File.WriteAllTextAsync(Path.Combine(bitcoinDir, "bitcoin.conf"),
                                     "regtest=1\ntxindex=1\nfallbackfee=0.0001\n[regtest]\ntestactivationheight=p2mr@1\n"
                                   + $"rpcport={RpcPort}\nport={P2PPort}\nlisten=0\n");
        Start(Path.Combine(_bitcoinDev, "build", "bin", "bitcoind"), [$"-datadir={bitcoinDir}"], bitcoinDir, "bitcoind");

        Rpc = new BitcoinRpc(bitcoinDir, "regtest", RpcPort, null);
        await WaitForAsync(() => Task.FromResult(File.Exists(Path.Combine(bitcoinDir, "regtest", ".cookie"))), "cookie", 30);
        await WaitForAsync(async () => await TryAsync(() => Rpc.GetBlockCountAsync()) is not null, "bitcoind RPC", 30);
        foreach (var wallet in new[] { "miner", PyWallet, OurWallet })
            await Rpc.CallAsync("createwallet", wallet);

        _miner = new BitcoinRpc(bitcoinDir, "regtest", RpcPort, "miner");
        _minerAddress = (await _miner.CallAsync("getnewaddress"))!.GetValue<string>();
        await MineAsync(110);
        foreach (var wallet in new[] { PyWallet, OurWallet })
        {
            using var rpc = new BitcoinRpc(bitcoinDir, "regtest", RpcPort, wallet);
            var address = (await rpc.CallAsync("getnewaddress"))!.GetValue<string>();
            // Several coins each, so channels opened back to back do not wait for change.
            for (var i = 0; i < 6; i++)
                await _miner.CallAsync("sendtoaddress", address, 2);
        }

        await MineAsync(1);
        StartPy();
        Ours = new PqlnNode(new PqlnNodeOptions
        {
            DataDirectory = Path.Combine(Root, "ours"),
            Network = "regtest",
            BitcoinDataDirectory = bitcoinDir,
            RpcPort = RpcPort,
            Wallet = OurWallet,
            PeerPort = OurPeerPort,
            ControlPort = OurControlPort,
            Delay = Delay,
            Poll = TimeSpan.FromMilliseconds(500),
            AllowEccClose = true // the ECC-leaf close scenario; off by default (NL-1436)
        })
        {
            Logger = line =>
            {
                lock (_ourLog)
                    _ourLog.AppendLine(line);
            }
        };
        Ours.Start();
        await WaitForAsync(async () => await TryAsync(() => PyAsync("getinfo")) is not null, "py-pqln control port", 60);
        PyNodeId = (await PyAsync("getinfo"))!["node_id"]!.GetValue<string>();
        await ConnectAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_started is null)
            return;
        if (Ours is not null)
            await Ours.DisposeAsync();

        await File.WriteAllTextAsync(Path.Combine(Root, "ours.log"), OurLog());
        foreach (var process in Enumerable.Reverse(_processes))
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
            }
            catch (Exception)
            {
                // Best effort: the process is ours and the directory is temporary.
            }
        }

        _miner?.Dispose();
        Rpc?.Dispose();
    }

    public string OurLog()
    {
        lock (_ourLog)
            return _ourLog.ToString();
    }

    public string PyLog() => File.Exists(Path.Combine(Root, "py.out")) ? File.ReadAllText(Path.Combine(Root, "py.out")) : "";

    /// <summary>We dial py-pqln (our node id is learned by it from our <c>init</c>).</summary>
    public async Task ConnectAsync()
    {
        await Ours.ControlAsync("connect", "127.0.0.1", PyPeerPort);
        await WaitForAsync(async () => (await PyAsync("getinfo"))!["peers"]!.AsArray().Count > 0, "py-pqln sees us", 30);
    }

    /// <summary>Stops the py-pqln process (a peer that goes away).</summary>
    public async Task StopPyAsync()
    {
        if (_py is { HasExited: false })
        {
            _py.Kill(entireProcessTree: true);
            await _py.WaitForExitAsync();
        }
    }

    /// <summary>Starts py-pqln again on its data directory and reconnects.</summary>
    public async Task RestartPyAsync()
    {
        await StopPyAsync();
        StartPy();
        await WaitForAsync(async () => await TryAsync(() => PyAsync("getinfo")) is not null, "py-pqln control port", 60);
        await ConnectAsync();
    }

    private void StartPy()
    {
        _py = Start("python3",
        [
            "-m", "pqln.node", "--datadir", Path.Combine(Root, "py"), "--network", "regtest", "--bitcoin-datadir",
            Path.Combine(Root, "bitcoind"), "--rpcport", RpcPort.ToString(), "--wallet", PyWallet, "--peer-port",
            PyPeerPort.ToString(), "--control-port", PyControlPort.ToString(), "--delay", Delay.ToString(), "--poll", "0.5"
        ], _pyPqln, "py");
    }

    private Process Start(string file, string[] arguments, string workingDirectory, string name)
    {
        var info = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        info.Environment["PQLN_BITCOIN_DEV"] = _bitcoinDev;
        var process = Process.Start(info) ?? throw new InvalidOperationException($"Cannot start {file}");
        var log = Path.Combine(Root, name + ".out");
        var gate = new Lock();
        void Append(string? line)
        {
            if (line is null)
                return;
            lock (gate)
                File.AppendAllText(log, line + "\n");
        }

        process.OutputDataReceived += (_, e) => Append(e.Data);
        process.ErrorDataReceived += (_, e) => Append(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _processes.Add(process);
        return process;
    }

    /// <summary>One request to py-pqln's control port (<c>pqln/cli.py</c>).</summary>
    public async Task<JsonNode?> PyAsync(string method, params object[] parameters)
    {
        using var client = new TcpClient();
        await client.ConnectAsync("127.0.0.1", PyControlPort);
        var request = new JsonObject
        {
            ["method"] = method,
            ["params"] = new JsonArray(parameters.Select(p => p switch
            {
                string s => (JsonNode?)JsonValue.Create(s),
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                _ => throw new ArgumentException("string, int or long")
            }).ToArray())
        };
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes(request.ToJsonString() + "\n"));
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromMinutes(15))
                ?? throw new InvalidOperationException("py-pqln closed the control connection");
        var answer = JsonNode.Parse(line)!;
        if (answer["error"] is { } error)
            throw new InvalidOperationException($"py-pqln: {error}");

        return answer["result"];
    }

    internal Task<JsonNode?> OursAsync(string method, params object?[] parameters) => Ours.ControlAsync(method, parameters);

    public async Task<JsonNode> PyChannelAsync(string channelId) =>
        (await PyAsync("listchannels"))!.AsArray().Single(c => c!["channel_id"]!.GetValue<string>() == channelId)!;

    internal async Task<JsonNode> OurChannelAsync(string channelId) =>
        (await OursAsync("listchannels"))!.AsArray().Single(c => c!["channel_id"]!.GetValue<string>() == channelId)!;

    public async Task MineAsync(int blocks) => await _miner!.CallAsync("generatetoaddress", blocks, _minerAddress);

    public async Task<JsonNode> TxAsync(string txId) => (await Rpc.CallAsync("getrawtransaction", txId, true))!;

    public async Task<bool> ConfirmedAsync(string? txId) =>
        txId is not null && await Rpc.ConfirmationsAsync(txId) > 0;

    /// <summary>Polls <paramref name="condition"/>, mining a block between polls when asked.</summary>
    public async Task WaitForAsync(Func<Task<bool>> condition, string what, int seconds = 180, bool mine = false)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return;
            if (mine)
                await MineAsync(1);
            await Task.Delay(500);
        }

        throw new TimeoutException($"timed out waiting for {what}\n---- ours\n{Tail(OurLog())}\n---- py-pqln\n{Tail(PyLog())}");
    }

    public void Record(string line)
    {
        File.AppendAllText(ResultsPath, line + "\n");
        TestContext.Current.TestOutputHelper?.WriteLine(line);
    }

    private static string Tail(string text) => string.Join('\n', text.Split('\n').TakeLast(40));

    private static async Task<object?> TryAsync<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (Exception)
        {
            return null;
        }
    }
}