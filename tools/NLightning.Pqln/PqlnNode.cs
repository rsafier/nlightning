using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace NLightning.Pqln;

using Domain.Crypto.Interfaces;
using Domain.Onchain.P2mr;
using Infrastructure.Bitcoin;
using Infrastructure.Bitcoin.Crypto.Shrincs;
using Infrastructure.Bitcoin.P2mr;

/// <summary>How a node is started (the options of <c>python3 -m pqln.node</c>).</summary>
internal sealed class PqlnNodeOptions
{
    public string DataDirectory { get; set; } = string.Empty;
    public string Network { get; set; } = "regtest";
    public string BitcoinDataDirectory { get; set; } = string.Empty;
    public int RpcPort { get; set; }
    public string Wallet { get; set; } = string.Empty;
    public int PeerPort { get; set; }
    public int ControlPort { get; set; }

    /// <summary>sat/vB for commitments, HTLC transactions and sweeps.</summary>
    public int FeeRate { get; set; } = 2;

    /// <summary>The <c>to_self_delay</c> we ask of the peer.</summary>
    public int Delay { get; set; } = 6;

    public int MinDepth { get; set; } = 1;
    public TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Accept a cooperative close the peer starts through the funding output's P-521 leaf. Off by default: that is
    /// the one place a peer can make this node sign with P-521 when it chooses, and the P-521 code is not
    /// constant-time (NL-1436). A close we start ourselves may always use the leaf.
    /// </summary>
    public bool AllowEccClose { get; set; }
}

/// <summary>
/// A peer for py-pqln (<c>github.com/ZeusLN/py-pqln</c> at <c>d5737a3</c>): a prototype Lightning node whose channels
/// are signed with SHRINCS over P2MR. NOT BOLT: peers exchange JSON lines over plain TCP on localhost, and a control
/// port takes one JSON request per connection. EXPERIMENTAL, for a P2MR regtest or SHRINCSNET test coins only
/// (<c>docs/agents/P2MR_PQC_PLAN.md</c>, NL-1440).
/// </summary>
internal sealed class PqlnNode : IAsyncDisposable
{
    private const int CltvDelta = 40;
    private const long DustLimit = 546;
    private const int MaxLineChars = 4 * 1024 * 1024;

    private readonly ServiceProvider _services;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string, Peer> _peers = new();
    private readonly ConcurrentDictionary<string, PqlnChannel> _channels = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _payments = new();
    private readonly Dictionary<string, PqlnInvoice> _invoices;
    private readonly Lock _invoiceLock = new();
    private readonly List<Task> _tasks = [];
    private readonly string _invoicesPath;
    private TcpListener? _peerListener;
    private TcpListener? _controlListener;

    public PqlnNode(PqlnNodeOptions options)
    {
        if (options.Network is not ("regtest" or "signet"))
            throw new ArgumentException("pqln runs on a P2MR regtest or on SHRINCSNET (signet) only");

        Options = options;
        DataDirectory = Path.GetFullPath(options.DataDirectory);
        Directory.CreateDirectory(Path.Combine(DataDirectory, "channels"));
        Directory.CreateDirectory(Path.Combine(DataDirectory, "keys"));
        var seedPath = Path.Combine(DataDirectory, "seed");
        var counterPath = Path.Combine(DataDirectory, "keys", "shrincs-counters.state");
        if (!File.Exists(seedPath))
        {
            // A new node: the counter journal is made once, with the seed. An existing seed without its journal is
            // never given a new one: every stateful signature then refuses.
            FileShrincsCounterStore.Create(counterPath);
            PqlnFiles.WriteSecret(seedPath, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        }

        Seed = Convert.FromHexString(File.ReadAllText(seedPath).Trim());
        NodeId = Convert.ToHexStringLower(SHA256.HashData([.. Seed, .. "pqln/node_id"u8]));
        Rpc = new BitcoinRpc(options.BitcoinDataDirectory, options.Network, options.RpcPort, options.Wallet);

        // One durable journal for every one-time counter of this node, bound to the SHRINCS service when it is built:
        // a claim is on disk, with the digest of its message, before its signature exists.
        _services = new ServiceCollection()
                   .AddSingleton<IShrincsCounterStore>(new FileShrincsCounterStore(counterPath))
                   .AddP2mrServices().BuildServiceProvider();
        Shrincs = _services.GetRequiredService<IShrincsService>();
        P521 = _services.GetRequiredService<IP521SchnorrService>();
        Verifier = new P2mrSpendVerifier(_services.GetRequiredService<IP2mrSigner>());

        _invoicesPath = Path.Combine(DataDirectory, "invoices.json");
        _invoices = File.Exists(_invoicesPath)
                        ? JsonSerializer.Deserialize<Dictionary<string, PqlnInvoice>>(File.ReadAllText(_invoicesPath)) ?? []
                        : [];
        foreach (var path in Directory.GetFiles(Path.Combine(DataDirectory, "channels"), "*.json").Order())
        {
            var data = PqlnChannel.LoadData(path);
            _channels[data.ChannelId] = new PqlnChannel(this, data);
        }
    }

    public PqlnNodeOptions Options { get; }
    public string DataDirectory { get; }
    public byte[] Seed { get; }
    public string NodeId { get; }
    public BitcoinRpc Rpc { get; }
    public IShrincsService Shrincs { get; }
    public IP521SchnorrService P521 { get; }
    public P2mrSpendVerifier Verifier { get; }
    public CancellationToken Stopping => _stop.Token;
    public string AddressHrp => Options.Network == "regtest" ? "bcrt" : "tb";
    public Action<string> Logger { get; set; } = _ => { };

    public void Log(string message) => Logger($"{DateTime.UtcNow:HH:mm:ss.fff} {message}");

    /// <summary>Starts the peer listener, the control listener and the chain watcher. Both listen on localhost.</summary>
    public void Start()
    {
        foreach (var channel in _channels.Values)
            _tasks.Add(channel.WorkerAsync(_stop.Token));

        _peerListener = new TcpListener(IPAddress.Loopback, Options.PeerPort);
        _peerListener.Start();
        _controlListener = new TcpListener(IPAddress.Loopback, Options.ControlPort);
        _controlListener.Start();
        _tasks.Add(AcceptLoopAsync(_peerListener, client => RunPeerAsync(new Peer(client))));
        _tasks.Add(AcceptLoopAsync(_controlListener, HandleControlAsync));
        _tasks.Add(WatcherAsync());
        Log($"node {NodeId}: peers on {Options.PeerPort}, control on {Options.ControlPort}");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _peerListener?.Stop();
        _controlListener?.Stop();
        foreach (var peer in _peers.Values)
            peer.Client.Close();
        try
        {
            await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
            // Stopping: the loops end by cancellation or a closed socket.
        }

        Rpc.Dispose();
        await _services.DisposeAsync();
        _stop.Dispose();
    }

    // ------------------------------------------------------------------ peers

    private sealed class Peer
    {
        public Peer(TcpClient client)
        {
            Client = client;
            Reader = new StreamReader(client.GetStream(), new UTF8Encoding(false));
            Writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { NewLine = "\n", AutoFlush = true };
        }

        public TcpClient Client { get; }
        public StreamReader Reader { get; }
        public StreamWriter Writer { get; }
        public SemaphoreSlim SendLock { get; } = new(1, 1);
        public string? NodeId { get; set; }
        public TaskCompletionSource<string> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task AcceptLoopAsync(TcpListener listener, Func<TcpClient, Task> handle)
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    await handle(client);
                }
                catch (Exception e)
                {
                    Log($"connection: {e.GetType().Name}: {e.Message}");
                }
                finally
                {
                    client.Close();
                }
            });
        }
    }

    private async Task RunPeerAsync(Peer peer)
    {
        try
        {
            await WriteLineAsync(peer, new JsonObject { ["type"] = "init", ["node_id"] = NodeId, ["network"] = Options.Network });
            var init = ParseLine(await ReadLineAsync(peer.Reader));
            var peerId = init?["node_id"]?.GetValue<string>();
            if (init?["type"]?.GetValue<string>() != "init" || init["network"]?.GetValue<string>() != Options.Network
                                                             || peerId is not { Length: 64 }
                                                             || !peerId.All(char.IsAsciiHexDigit))
                throw new PqlnProtocolException("bad init");

            peer.NodeId = peerId;
            _peers[peerId] = peer;
            peer.Ready.TrySetResult(peerId);
            Log($"peer {peerId} connected");
            while (await ReadLineAsync(peer.Reader) is { } line)
            {
                if (ParseLine(line) is not { } message || message["type"] is null)
                    throw new PqlnProtocolException("not a message");

                Log($"<- {peerId[..8]} {message["type"]}");
                Dispatch(peerId, message);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or JsonException
                                      or PqlnProtocolException or OperationCanceledException)
        {
            peer.Ready.TrySetException(e);
            Log($"peer: {e.Message}");
        }
        finally
        {
            if (peer.NodeId is not null)
                _peers.TryRemove(new KeyValuePair<string, Peer>(peer.NodeId, peer));
            peer.Client.Close();
        }
    }

    private static JsonObject? ParseLine(string? line) => line is null ? null : JsonNode.Parse(line) as JsonObject;

    /// <summary>One line, bounded: a peer cannot make us buffer without limit.</summary>
    private async Task<string?> ReadLineAsync(StreamReader reader)
    {
        var line = await reader.ReadLineAsync(_stop.Token);
        if (line is { Length: > MaxLineChars })
            throw new PqlnProtocolException("line too long");

        return line;
    }

    private static async Task WriteLineAsync(Peer peer, JsonObject message)
    {
        await peer.SendLock.WaitAsync();
        try
        {
            await peer.Writer.WriteLineAsync(message.ToJsonString());
        }
        finally
        {
            peer.SendLock.Release();
        }
    }

    public async Task SendAsync(string peerId, JsonObject message)
    {
        if (!_peers.TryGetValue(peerId, out var peer))
            throw new PqlnProtocolException("peer not connected");

        Log($"-> {peerId[..8]} {message["type"]}");
        await WriteLineAsync(peer, message);
    }

    private void Dispatch(string peerId, JsonObject message)
    {
        var channelId = message["channel_id"]?.GetValue<string>();
        if (channelId is not { Length: 64 } || !channelId.All(char.IsAsciiHexDigit))
            throw new PqlnProtocolException("bad channel id");

        if (!_channels.TryGetValue(channelId, out var channel))
        {
            if (message["type"]!.GetValue<string>() != "open_channel")
            {
                Log($"message {message["type"]} for unknown channel {channelId}");
                return;
            }

            channel = new PqlnChannel(this, new PqlnChannelData
            {
                ChannelId = channelId.ToLowerInvariant(),
                PeerId = peerId,
                IsOpener = false,
                ChanIndex = NextIndex()
            });
            _channels[channelId] = channel;
            _tasks.Add(channel.WorkerAsync(_stop.Token));
        }
        else if (channel.Data.PeerId != peerId)
        {
            throw new PqlnProtocolException("that channel belongs to another peer");
        }

        channel.Enqueue(message);
    }

    private int NextIndex()
    {
        var path = Path.Combine(DataDirectory, "next_index");
        var next = File.Exists(path) ? int.Parse(File.ReadAllText(path)) : 0;
        PqlnFiles.WriteAtomic(path, (next + 1).ToString(CultureInfo.InvariantCulture));
        return next;
    }

    // ------------------------------------------------------------------ invoices and payments

    public PqlnInvoice? FindInvoice(string paymentHash)
    {
        lock (_invoiceLock)
            return _invoices.GetValueOrDefault(paymentHash);
    }

    public void SaveInvoices()
    {
        lock (_invoiceLock)
            PqlnFiles.WriteSecret(_invoicesPath, JsonSerializer.Serialize(_invoices));
    }

    public void PaymentSettled(string paymentHash, string preimage)
    {
        if (_payments.TryGetValue(paymentHash, out var payment))
            payment.TrySetResult(preimage);
    }

    public void PaymentFailed(string paymentHash)
    {
        if (_payments.TryGetValue(paymentHash, out var payment))
            payment.TrySetException(new PqlnProtocolException("payment failed"));
    }

    /// <summary>A fresh bech32m script of bitcoind's wallet, for closes and sweeps.</summary>
    public async Task<string> WalletScriptAsync()
    {
        var address = (await Rpc.CallAsync("getnewaddress", "", "bech32m"))!.GetValue<string>();
        return (await Rpc.CallAsync("getaddressinfo", address))!["scriptPubKey"]!.GetValue<string>();
    }

    // ------------------------------------------------------------------ control

    /// <summary>
    /// The control surface, the methods of py-pqln's control port: getinfo, connect, open, listchannels, invoice,
    /// pay, payasync, settle, close, forceclose, cheat.
    /// </summary>
    public Task<JsonNode?> ControlAsync(string method, params object?[] parameters)
    {
        var arguments = parameters.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture) ?? string.Empty).ToArray();
        return method switch
        {
            "getinfo" => GetInfoAsync(),
            "connect" => ConnectAsync(arguments),
            "open" => OpenAsync(arguments),
            "listchannels" => ListChannelsAsync(),
            "invoice" => Task.FromResult(Invoice(arguments)),
            "pay" or "payasync" => PayAsync(method, arguments),
            "settle" => SettleAsync(arguments),
            "close" or "forceclose" or "cheat" => CloseAsync(method, arguments),
            _ => throw new PqlnProtocolException($"unknown method {method}")
        };
    }

    private static long Number(string[] arguments, int index) =>
        index < arguments.Length && long.TryParse(arguments[index], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture,
                                                  out var number)
            ? number
            : throw new PqlnProtocolException($"parameter {index + 1} must be a number");

    private static string Text(string[] arguments, int index) =>
        index < arguments.Length ? arguments[index] : throw new PqlnProtocolException($"parameter {index + 1} is missing");

    private async Task<JsonNode?> GetInfoAsync() => new JsonObject
    {
        ["node_id"] = NodeId,
        ["network"] = Options.Network,
        ["peer_port"] = Options.PeerPort,
        ["height"] = await Rpc.GetBlockCountAsync(),
        ["peers"] = new JsonArray(_peers.Keys.Select(k => (JsonNode?)k).ToArray()),
        ["channels"] = _channels.Count
    };

    private async Task<JsonNode?> ConnectAsync(string[] arguments)
    {
        if (Text(arguments, 0) is not ("127.0.0.1" or "localhost"))
            throw new PqlnProtocolException("the peer protocol is plain text: localhost only");

        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, (int)Number(arguments, 1), _stop.Token);
        var peer = new Peer(client);
        _tasks.Add(RunPeerAsync(peer));
        return new JsonObject { ["node_id"] = await peer.Ready.Task.WaitAsync(TimeSpan.FromSeconds(10)) };
    }

    private async Task<JsonNode?> OpenAsync(string[] arguments)
    {
        var peerId = Text(arguments, 0);
        var fundingSat = Number(arguments, 1);
        if (!_peers.ContainsKey(peerId))
            throw new PqlnProtocolException("peer not connected");

        var channel = new PqlnChannel(this, new PqlnChannelData
        {
            ChannelId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            PeerId = peerId,
            IsOpener = true,
            ChanIndex = NextIndex(),
            FundingSat = fundingSat,
            FeeRate = Options.FeeRate,
            DustLimit = DustLimit,
            RemoteDelay = Options.Delay
        });
        _channels[channel.Data.ChannelId] = channel;
        _tasks.Add(channel.WorkerAsync(_stop.Token));
        return await channel.RunAsync(channel.OpenAsync);
    }

    private async Task<JsonNode?> ListChannelsAsync()
    {
        var list = new JsonArray();
        foreach (var channel in _channels.Values)
            list.Add(await channel.SummaryAsync());

        return list;
    }

    private JsonNode? Invoice(string[] arguments)
    {
        var amountMsat = Number(arguments, 0);
        var hold = arguments.Length > 1 && arguments[1] is "True" or "true" or "hold";
        var preimage = RandomNumberGenerator.GetBytes(32);
        var paymentHash = Convert.ToHexStringLower(SHA256.HashData(preimage));
        lock (_invoiceLock)
            _invoices[paymentHash] = new PqlnInvoice
            {
                Preimage = Convert.ToHexStringLower(preimage),
                AmountMsat = amountMsat,
                Hold = hold
            };

        SaveInvoices();
        return new JsonObject { ["invoice"] = $"pqln:{NodeId}:{amountMsat}:{paymentHash}", ["payment_hash"] = paymentHash };
    }

    private async Task<JsonNode?> PayAsync(string method, string[] arguments)
    {
        var parts = Text(arguments, 0).Split(':');
        if (parts.Length != 4 || parts[0] != "pqln" || parts[3].Length != 64 || !parts[3].All(char.IsAsciiHexDigit)
         || !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var amountMsat))
            throw new PqlnProtocolException("not a pqln invoice");

        var paymentHash = parts[3].ToLowerInvariant();
        var channel = _channels.Values.FirstOrDefault(
                          c => c.Data.PeerId == parts[1] && c.Data.State == PqlnChannelStates.Normal
                            && (arguments.Length < 2 || c.Data.ChannelId.StartsWith(arguments[1], StringComparison.Ordinal)))
                   ?? throw new PqlnProtocolException("no NORMAL channel with the payee");
        var payment = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _payments[paymentHash] = payment;
        var cltv = await Rpc.GetBlockCountAsync() + CltvDelta;
        var htlcId = await channel.RunAsync(() => channel.PayAsync(amountMsat, paymentHash, cltv));
        if (method == "payasync")
            return new JsonObject { ["htlc_id"] = htlcId, ["cltv_expiry"] = cltv, ["channel_id"] = channel.Data.ChannelId };

        return new JsonObject
        {
            ["preimage"] = await payment.Task.WaitAsync(TimeSpan.FromMinutes(10)),
            ["payment_hash"] = paymentHash,
            ["channel_id"] = channel.Data.ChannelId
        };
    }

    /// <summary>Settles (or with "fail" fails) the HTLC a hold invoice is holding.</summary>
    private async Task<JsonNode?> SettleAsync(string[] arguments)
    {
        var invoice = FindInvoice(Text(arguments, 0)) ?? throw new PqlnProtocolException("unknown invoice");
        if (invoice.HeldChannelId is null || invoice.HeldHtlcId is null)
            throw new PqlnProtocolException("the invoice holds no HTLC");

        var channel = _channels[invoice.HeldChannelId];
        var fail = arguments.Length > 1 && arguments[1] == "fail";
        await channel.RunAsync(() => channel.SettleHeldAsync(invoice.HeldHtlcId.Value, fail ? null : invoice.Preimage));
        invoice.Status = fail ? "failed" : "paid";
        SaveInvoices();
        return new JsonObject { ["status"] = invoice.Status };
    }

    private Task<JsonNode?> CloseAsync(string method, string[] arguments)
    {
        var prefix = Text(arguments, 0);
        var matches = _channels.Values.Where(c => c.Data.ChannelId.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (matches.Count != 1)
            throw new PqlnProtocolException("no single channel with that id");

        var channel = matches[0];
        return method switch
        {
            "close" => channel.RunAsync(() => channel.CloseAsync(arguments.Length > 1 ? arguments[1] : "pqc")),
            "forceclose" => channel.RunAsync(channel.ForceCloseAsync),
            _ => channel.RunAsync(() => channel.CheatAsync(Number(arguments, 1)))
        };
    }

    /// <summary>One request per connection: <c>{"method", "params"}</c> in, <c>{"result"}</c> or <c>{"error"}</c> out.</summary>
    private async Task HandleControlAsync(TcpClient client)
    {
        using var reader = new StreamReader(client.GetStream(), new UTF8Encoding(false));
        await using var writer = new StreamWriter(client.GetStream(), new UTF8Encoding(false)) { NewLine = "\n" };
        JsonObject answer;
        try
        {
            var request = ParseLine(await ReadLineAsync(reader)) ?? throw new PqlnProtocolException("no request");
            var parameters = (request["params"] as JsonArray ?? []).Select(p => (object?)p?.ToString()).ToArray();
            answer = new JsonObject { ["result"] = await ControlAsync(request["method"]!.GetValue<string>(), parameters) };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            answer = new JsonObject { ["error"] = $"{e.GetType().Name}: {e.Message}" };
        }

        await writer.WriteLineAsync(answer.ToJsonString());
        await writer.FlushAsync();
    }

    // ------------------------------------------------------------------ chain

    private async Task<string?> FindSpenderAsync(string txId, int vout, int fromHeight)
    {
        bool Spends(JsonNode? tx) =>
            tx?["vin"] is JsonArray inputs && inputs.Any(i => i?["txid"]?.GetValue<string>() == txId
                                                           && i["vout"]?.GetValue<int>() == vout);

        foreach (var mempoolTxId in (await Rpc.CallAsync("getrawmempool"))!.AsArray())
        {
            var tx = await Rpc.CallAsync("getrawtransaction", mempoolTxId!.GetValue<string>(), true);
            if (Spends(tx))
                return tx!["hex"]!.GetValue<string>();
        }

        var tip = await Rpc.GetBlockCountAsync();
        for (var height = fromHeight; height <= tip; height++)
        {
            var hash = (await Rpc.CallAsync("getblockhash", height))!.GetValue<string>();
            var block = await Rpc.CallAsync("getblock", hash, 2);
            foreach (var tx in block!["tx"]!.AsArray())
                if (Spends(tx))
                    return tx!["hex"]!.GetValue<string>();
        }

        return null;
    }

    /// <summary>Polls bitcoind: funding depth, a spent funding output, and ripe on-chain jobs.</summary>
    private async Task WatcherAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var height = await Rpc.GetBlockCountAsync();
                foreach (var channel in _channels.Values)
                {
                    var d = channel.Data;
                    if (!channel.HasKeys || d.FundingTxId is null || d.State == PqlnChannelStates.Opening)
                        continue;

                    if (d is { State: PqlnChannelStates.AwaitingFunding, SentReady: false })
                    {
                        var confirmations = await Rpc.ConfirmationsAsync(d.FundingTxId);
                        if (confirmations >= d.MinDepth)
                        {
                            // The chain must show the output the channel was signed for.
                            var funding = PqlnTransactions.Parse(await Rpc.GetRawTransactionAsync(d.FundingTxId));
                            var (script, amount) = channel.ExpectedFunding();
                            if (d.FundingVout >= funding.Outputs.Count
                             || funding.Outputs[d.FundingVout].Value.Satoshi != amount
                             || !funding.Outputs[d.FundingVout].ScriptPubKey.ToBytes().AsSpan().SequenceEqual(script))
                            {
                                Log("funding output does not match the channel");
                                continue;
                            }

                            var lockedAt = height - confirmations + 1;
                            _ = channel.RunAsync(() => channel.FundingLockedAsync(lockedAt));
                        }
                    }

                    if (d.SpendingTxId is null && await Rpc.ConfirmationsAsync(d.FundingTxId) >= 0
                                               && !await Rpc.IsUnspentAsync(d.FundingTxId, d.FundingVout))
                    {
                        var spender = await FindSpenderAsync(d.FundingTxId, d.FundingVout,
                                                             d.FundingHeight ?? Math.Max(0, height - 50));
                        if (spender is not null)
                            _ = channel.RunAsync(() => channel.FundingSpentAsync(spender));
                    }

                    if (!channel.TickPending && d.Jobs.Any(j => !j.Done))
                    {
                        channel.TickPending = true;
                        _ = channel.RunAsync(() => channel.TickAsync(height));
                    }
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Log($"watcher: {e.GetType().Name}: {e.Message}");
            }

            try
            {
                await Task.Delay(Options.Poll, _stop.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}