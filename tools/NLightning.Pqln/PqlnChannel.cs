using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using NBitcoin;

namespace NLightning.Pqln;

using Domain.Onchain.P2mr;

/// <summary>
/// One channel of the py-pqln protocol: its persisted state, its keys and the worker that runs its flows one at a
/// time (<c>ChannelRuntime</c> of <c>pqln/node.py</c>). Messages from the peer and commands from the control surface
/// go through one queue; a flow that waits for a message defers the commands it meets.
/// </summary>
/// <remarks>
/// Channel updates are serialized as in py-pqln: one side proposes updates and a <c>commitment_signed</c>, the other
/// answers <c>revoke_and_ack</c> and <c>commitment_signed</c>, the first answers <c>revoke_and_ack</c>. Proposals
/// that cross are not handled. State is saved before every message that depends on it is sent.
/// </remarks>
internal sealed class PqlnChannel
{
    private const int MinFinalCltv = 10;
    private static readonly TimeSpan s_receiveTimeout = TimeSpan.FromMinutes(10);
    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    private readonly PqlnNode _node;
    private readonly Channel<(JsonObject? Message, Command? Command)> _queue =
        Channel.CreateUnbounded<(JsonObject?, Command?)>();
    private readonly List<Command> _deferred = [];
    private readonly string _path;
    private PqlnChannelKeys? _keys;
    private PqlnTransactions? _tx;

    public PqlnChannel(PqlnNode node, PqlnChannelData data)
    {
        _node = node;
        Data = data;
        _path = Path.Combine(node.DataDirectory, "channels", data.ChannelId + ".json");
    }

    public PqlnChannelData Data { get; }
    public bool TickPending { get; set; }
    public bool HasKeys => _keys is not null;
    private PqlnChannelKeys Keys => _keys ?? throw new InvalidOperationException("The channel keys are not loaded");
    private PqlnTransactions Tx => _tx ?? throw new InvalidOperationException("The channel keys are not loaded");
    private BitcoinRpc Rpc => _node.Rpc;
    private string Me => Data.IsOpener ? PqlnParty.Opener : PqlnParty.Accepter;
    private string Them => PqlnParty.Other(Me);

    private sealed record Command(Func<Task<JsonNode?>> Run, TaskCompletionSource<JsonNode?> Result);

    public static PqlnChannelData LoadData(string path) =>
        JsonSerializer.Deserialize<PqlnChannelData>(File.ReadAllText(path)) ?? throw new InvalidDataException(path);

    public void Enqueue(JsonObject message) => _queue.Writer.TryWrite((message, null));

    /// <summary>Queues a command for the worker and returns its result.</summary>
    public Task<JsonNode?> RunAsync(Func<Task<JsonNode?>> command)
    {
        var result = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Writer.TryWrite((null, new Command(command, result)));
        return result.Task;
    }

    public async Task WorkerAsync(CancellationToken ct)
    {
        if (Data.LocalKeys.Count > 0)
            await LoadKeysAsync();

        while (!ct.IsCancellationRequested)
        {
            JsonObject? message = null;
            Command? command;
            if (_deferred.Count > 0)
            {
                command = _deferred[0];
                _deferred.RemoveAt(0);
            }
            else
            {
                try
                {
                    (message, command) = await _queue.Reader.ReadAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            try
            {
                if (command is not null)
                    command.Result.TrySetResult(await command.Run());
                else
                    await OnMessageAsync(message!);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _node.Log($"channel {Short}: {e.GetType().Name}: {e.Message}");
                command?.Result.TrySetException(e);
                if (command is null || e is not PqlnProtocolException)
                {
                    try
                    {
                        await SendAsync(new JsonObject { ["type"] = "error", ["message"] = e.Message });
                    }
                    catch (Exception)
                    {
                        // The peer is gone: nothing to tell it.
                    }
                }
            }
        }
    }

    private string Short => Data.ChannelId[..8];

    private async Task LoadKeysAsync()
    {
        if (_keys is not null)
            return;

        _keys = await PqlnChannelKeys.LoadAsync(_node.Seed, Path.Combine(_node.DataDirectory, "keys"), Data.ChanIndex,
                                                _node.Shrincs, _node.P521, _node.Stopping);
        _tx = new PqlnTransactions(Data);
    }

    private void Save() => PqlnFiles.WriteAtomic(_path, JsonSerializer.Serialize(Data, s_json));

    private Task SendAsync(JsonObject message)
    {
        message["channel_id"] = Data.ChannelId;
        return _node.SendAsync(Data.PeerId, message);
    }

    /// <summary>The next message of one of <paramref name="types"/>; commands met meanwhile are deferred.</summary>
    private async Task<JsonObject> ReceiveAsync(params string[] types)
    {
        using var timeout = new CancellationTokenSource(s_receiveTimeout);
        while (true)
        {
            var (message, command) = await _queue.Reader.ReadAsync(timeout.Token);
            if (command is not null)
            {
                _deferred.Add(command);
                continue;
            }

            var type = Str(message!, "type");
            if (type == "error")
                throw new PqlnProtocolException($"peer error: {message!["message"]}");
            if (types.Length > 0 && !types.Contains(type))
                throw new PqlnProtocolException($"expected {string.Join("/", types)}, got {type}");

            return message!;
        }
    }

    private async Task OnMessageAsync(JsonObject message)
    {
        switch (Str(message, "type"))
        {
            case "open_channel":
                await AcceptAsync(message);
                break;
            case "channel_ready":
                Data.RemoteRevHashes["1"] = Hex32(message, "next_revocation_hash");
                Data.GotReady = true;
                MaybeNormal();
                Save();
                break;
            case "update_add_htlc" or "update_fulfill_htlc" or "update_fail_htlc":
                await RespondRoundAsync(message);
                break;
            case "shutdown":
                await RespondCloseAsync(message);
                break;
            case "error":
                _node.Log($"peer error on {Short}: {message["message"]}");
                break;
            case var other:
                throw new PqlnProtocolException($"unexpected {other}");
        }
    }

    private void MaybeNormal()
    {
        if (Data is { GotReady: true, SentReady: true, State: PqlnChannelStates.AwaitingFunding })
        {
            Data.State = PqlnChannelStates.Normal;
            _node.Log($"channel {Short} is NORMAL");
        }
    }

    // ------------------------------------------------------------------ opening

    private static Dictionary<string, string> CheckKeys(JsonNode? keys)
    {
        var result = new Dictionary<string, string>();
        foreach (var role in PqlnChannelKeys.ShrincsRoles)
        {
            var key = HexOf(keys?[role]?.GetValue<string>());
            if (key.Length != P2mrConstants.PqcKeyShrincsLen || key[0] != P2mrConstants.KeyTypeShrincs)
                throw new PqlnProtocolException($"bad SHRINCS {role} key");
            result[role] = Convert.ToHexStringLower(key);
        }

        foreach (var role in PqlnChannelKeys.P521Roles)
        {
            var key = HexOf(keys?[role]?.GetValue<string>());
            if (key.Length != P2mrConstants.P521PubKeyLen)
                throw new PqlnProtocolException($"bad P-521 {role} key");
            result[role] = Convert.ToHexStringLower(key);
        }

        return result;
    }

    /// <summary>Opens the channel as its funder, from bitcoind's wallet (<c>cmd_open</c>).</summary>
    public async Task<JsonNode?> OpenAsync()
    {
        var d = Data;
        await LoadKeysAsync();
        d.LocalKeys = Keys.Public();
        Save();
        await SendAsync(new JsonObject
        {
            ["type"] = "open_channel",
            ["funding_sat"] = d.FundingSat,
            ["feerate"] = d.FeeRate,
            ["dust_limit"] = d.DustLimit,
            ["to_self_delay"] = d.RemoteDelay,
            ["keys"] = KeysNode(d.LocalKeys),
            ["first_revocation_hash"] = Convert.ToHexStringLower(Keys.RevocationHash(0))
        });
        var accept = await ReceiveAsync("accept_channel");
        d.RemoteKeys = CheckKeys(accept["keys"]);
        d.LocalDelay = Int(accept, "to_self_delay");
        d.MinDepth = Int(accept, "minimum_depth");
        d.RemoteRevHashes["0"] = Hex32(accept, "first_revocation_hash");

        var script = Tx.Funding().ScriptPubKey;
        var address = P2mrAddress.Encode(_node.AddressHrp, script.AsSpan(2));
        var amount = (d.FundingSat / 100_000_000m).ToString("F8", System.Globalization.CultureInfo.InvariantCulture);
        var raw = (await Rpc.CallAsync("createrawtransaction", new JsonArray(),
                                       new JsonArray(new JsonObject { [address] = amount })))!.GetValue<string>();
        var unsigned = (await Rpc.CallAsync("fundrawtransaction", raw,
                                            new JsonObject { ["fee_rate"] = d.FeeRate, ["lockUnspents"] = true }))!
            ["hex"]!.GetValue<string>();
        var fundingTx = PqlnTransactions.Parse(unsigned);
        var vout = -1;
        for (var i = 0; i < fundingTx.Outputs.Count; i++)
            if (fundingTx.Outputs[i].ScriptPubKey.ToBytes().AsSpan().SequenceEqual(script))
                vout = i;
        if (vout < 0 || fundingTx.Outputs[vout].Value.Satoshi != d.FundingSat)
            throw new InvalidOperationException("bitcoind's funding transaction does not pay the channel");

        d.FundingTxId = fundingTx.GetHash().ToString();
        d.FundingVout = vout;
        d.Snap = new PqlnSnapshot { OpenerMsat = d.FundingSat * 1000 };

        var (remoteTx, signature, _) = await SignRemoteCommitmentAsync(0, d.Snap, RemoteRevHash(0));
        RecordRemoteCommit(remoteTx, 0, d.Snap);
        d.RemoteCommitTxId = remoteTx.GetHash().ToString();
        d.RemoteN = 0;
        Save();
        await SendAsync(new JsonObject
        {
            ["type"] = "funding_created",
            ["funding_txid"] = d.FundingTxId,
            ["funding_vout"] = vout,
            ["sig"] = Convert.ToHexStringLower(signature)
        });

        var fundingSigned = await ReceiveAsync("funding_signed");
        var localTx = VerifyLocalCommitment(0, d.Snap, Str(fundingSigned, "sig"), []);
        SetLocalCommit(0, d.Snap, Str(fundingSigned, "sig"), [], localTx);
        d.State = PqlnChannelStates.AwaitingFunding;
        Save();

        // Only now, with the peer's signature for our commitment 0 stored, does the funding leave.
        var signed = await Rpc.CallAsync("signrawtransactionwithwallet", unsigned);
        if (signed?["complete"]?.GetValue<bool>() != true)
            throw new InvalidOperationException("bitcoind did not sign the funding transaction");

        var signedHex = signed["hex"]!.GetValue<string>();
        if (PqlnTransactions.Parse(signedHex).GetHash().ToString() != d.FundingTxId)
            throw new InvalidOperationException("The signed funding transaction has another id");

        await Rpc.CallAsync("sendrawtransaction", signedHex);
        _node.Log($"funding {d.FundingTxId}:{vout} broadcast");
        return new JsonObject
        {
            ["channel_id"] = d.ChannelId,
            ["funding_txid"] = d.FundingTxId,
            ["funding_vout"] = vout,
            ["funding_address"] = address
        };
    }

    /// <summary>Accepts a channel the peer opens (<c>flow_accept</c>).</summary>
    private async Task AcceptAsync(JsonObject open)
    {
        var d = Data;
        var remoteKeys = CheckKeys(open["keys"]);
        var fundingSat = Long(open, "funding_sat");
        if (fundingSat is < 20_000 or > 2_100_000_000_000_000)
            throw new PqlnProtocolException("funding too small");

        var feeRate = Int(open, "feerate");
        var delay = Int(open, "to_self_delay");
        if (feeRate is < 1 or > 1_000 || delay is < 1 or > 2_016 || Long(open, "dust_limit") is < 330 or > 100_000)
            throw new PqlnProtocolException("channel parameters out of range");

        await LoadKeysAsync();
        d.FundingSat = fundingSat;
        d.FeeRate = feeRate;
        d.DustLimit = Long(open, "dust_limit");
        d.LocalDelay = delay;
        d.RemoteDelay = _node.Options.Delay;
        d.MinDepth = _node.Options.MinDepth;
        d.RemoteKeys = remoteKeys;
        d.LocalKeys = Keys.Public();
        d.RemoteRevHashes["0"] = Hex32(open, "first_revocation_hash");
        Save();
        await SendAsync(new JsonObject
        {
            ["type"] = "accept_channel",
            ["to_self_delay"] = d.RemoteDelay,
            ["minimum_depth"] = d.MinDepth,
            ["keys"] = KeysNode(d.LocalKeys),
            ["first_revocation_hash"] = Convert.ToHexStringLower(Keys.RevocationHash(0))
        });
        var created = await ReceiveAsync("funding_created");
        d.FundingTxId = Convert.ToHexStringLower(HexOf(Str(created, "funding_txid"), 32));
        d.FundingVout = Int(created, "funding_vout");
        d.Snap = new PqlnSnapshot { OpenerMsat = d.FundingSat * 1000 };
        var localTx = VerifyLocalCommitment(0, d.Snap, Str(created, "sig"), []);
        SetLocalCommit(0, d.Snap, Str(created, "sig"), [], localTx);
        var (remoteTx, signature, _) = await SignRemoteCommitmentAsync(0, d.Snap, RemoteRevHash(0));
        RecordRemoteCommit(remoteTx, 0, d.Snap);
        d.RemoteCommitTxId = remoteTx.GetHash().ToString();
        d.RemoteN = 0;
        d.State = PqlnChannelStates.AwaitingFunding;
        Save();
        await SendAsync(new JsonObject { ["type"] = "funding_signed", ["sig"] = Convert.ToHexStringLower(signature) });
    }

    /// <summary>The funding has its depth: send <c>channel_ready</c> with our revocation hash 1.</summary>
    public async Task<JsonNode?> FundingLockedAsync(int height)
    {
        var d = Data;
        if (d.SentReady)
            return null;

        d.FundingHeight = height;
        d.SentReady = true;
        Save();
        await SendAsync(new JsonObject
        {
            ["type"] = "channel_ready",
            ["next_revocation_hash"] = Convert.ToHexStringLower(Keys.RevocationHash(1))
        });
        MaybeNormal();
        Save();
        return null;
    }

    private void RecordRemoteCommit(Transaction tx, long n, PqlnSnapshot snap) =>
        Data.RemoteCommits[tx.GetHash().ToString()] = new PqlnRemoteCommit
        {
            N = n,
            Snap = snap.Clone(),
            RevHash = Data.RemoteRevHashes[n.ToString(System.Globalization.CultureInfo.InvariantCulture)]
        };

    private void SetLocalCommit(long n, PqlnSnapshot snap, string sig, Dictionary<string, string> htlcSigs, Transaction tx)
    {
        var commit = new PqlnLocalCommit
        {
            N = n,
            Snap = snap.Clone(),
            Sig = sig,
            HtlcSigs = htlcSigs,
            TxId = tx.GetHash().ToString()
        };
        Data.LocalCommit = commit;
        Data.LocalHistory[Key(n)] = commit;
        Data.LocalN = n;
    }

    // ------------------------------------------------------------------ commitments

    /// <summary>
    /// Our signatures for the counterparty's commitment <paramref name="n"/>: one of the funding input, one of each
    /// HTLC transaction. Each takes a one-time SHRINCS key, committed before the signature is made.
    /// </summary>
    private async Task<(Transaction Tx, byte[] Signature, Dictionary<string, string> HtlcSigs)> SignRemoteCommitmentAsync(
        long n, PqlnSnapshot snap, byte[] revocationHash)
    {
        var (tx, outputs) = Tx.Commitment(false, n, snap, revocationHash);
        var signature = await Keys.SignPqcAsync("funding", Tx.CommitmentSighash(tx), _node.Stopping);
        var htlcSigs = new Dictionary<string, string>();
        foreach (var (id, htlcTx) in Tx.HtlcTxs(false, tx, outputs, revocationHash))
            htlcSigs[Key(id)] = Convert.ToHexStringLower(
                await Keys.SignPqcAsync("htlc", PqlnTransactions.HtlcSighash(htlcTx), _node.Stopping));

        return (tx, signature, htlcSigs);
    }

    /// <summary>Checks the peer's signatures for our commitment <paramref name="n"/> and its HTLC transactions.</summary>
    private Transaction VerifyLocalCommitment(long n, PqlnSnapshot snap, string sigHex, Dictionary<string, string> htlcSigs)
    {
        var revocationHash = Keys.RevocationHash(n);
        var (tx, outputs) = Tx.Commitment(true, n, snap, revocationHash);
        if (!Keys.VerifyPqc(Tx.Pub(false, "funding"), Tx.CommitmentSighash(tx), HexOf(sigHex)))
            throw new PqlnProtocolException($"bad signature for our commitment {n}");

        var htlcTxs = Tx.HtlcTxs(true, tx, outputs, revocationHash);
        if (!htlcSigs.Keys.Order().SequenceEqual(htlcTxs.Keys.Select(Key).Order()))
            throw new PqlnProtocolException("HTLC signatures do not match the HTLC outputs");

        foreach (var (id, htlcTx) in htlcTxs)
        {
            if (!Keys.VerifyPqc(Tx.Pub(false, "htlc"), PqlnTransactions.HtlcSighash(htlcTx), HexOf(htlcSigs[Key(id)])))
                throw new PqlnProtocolException($"bad signature for the HTLC transaction of HTLC {id}");
        }

        return tx;
    }

    private byte[] RemoteRevHash(long n) => Convert.FromHexString(Data.RemoteRevHashes[Key(n)]);

    // ------------------------------------------------------------------ updates

    /// <summary>Applies one update of <paramref name="proposer"/> to a snapshot, with py-pqln's checks.</summary>
    private void ApplyUpdate(PqlnSnapshot snap, JsonObject update, string proposer)
    {
        var type = Str(update, "type");
        var id = Long(update, "id");
        if (type == "update_add_htlc")
        {
            var amount = Long(update, "amount_msat");
            var cltv = Long(update, "cltv_expiry");
            if (id != snap.NextHtlcId)
                throw new PqlnProtocolException($"HTLC id {id}, expected {snap.NextHtlcId}");
            if (amount <= 0 || amount > snap.Balance(proposer))
                throw new PqlnProtocolException("HTLC amount out of range");
            if (cltv is < 1 or >= 500_000_000)
                throw new PqlnProtocolException("HTLC expiry out of range");

            snap.NextHtlcId++;
            snap.Add(proposer, -amount);
            snap.Htlcs.Add(new PqlnHtlc
            {
                Id = id,
                Offerer = proposer,
                AmountMsat = amount,
                PaymentHash = Hex32(update, "payment_hash"),
                CltvExpiry = (int)cltv
            });
            return;
        }

        if (type is not ("update_fulfill_htlc" or "update_fail_htlc"))
            throw new PqlnProtocolException($"not an update: {type}");

        var htlc = snap.Htlcs.SingleOrDefault(h => h.Id == id) ?? throw new PqlnProtocolException($"unknown HTLC {id}");
        update["payment_hash"] = htlc.PaymentHash;
        if (htlc.Offerer == proposer)
            throw new PqlnProtocolException("only the receiver of an HTLC settles it");

        if (type == "update_fulfill_htlc")
        {
            var preimage = HexOf(Str(update, "preimage"), 32);
            if (Convert.ToHexStringLower(SHA256.HashData(preimage)) != htlc.PaymentHash)
                throw new PqlnProtocolException("wrong preimage");

            snap.Add(proposer, htlc.AmountMsat);
            Data.Preimages[htlc.PaymentHash] = Convert.ToHexStringLower(preimage);
        }
        else
        {
            snap.Add(htlc.Offerer, htlc.AmountMsat);
        }

        snap.Htlcs.Remove(htlc);
    }

    /// <summary>The peer revokes its commitment <c>remote_n</c>: check the secret, store it, move on.</summary>
    private void ProcessRevokeAndAck(JsonObject message)
    {
        var d = Data;
        var old = d.RemoteN;
        var secret = HexOf(Str(message, "secret"), 32);
        if (!SHA256.HashData(secret).AsSpan().SequenceEqual(RemoteRevHash(old)))
            throw new PqlnProtocolException($"secret does not match revocation hash of commitment {old}");

        d.RemoteSecrets[Key(old)] = Convert.ToHexStringLower(secret);
        d.RemoteRevHashes[Key(old + 2)] = Hex32(message, "next_revocation_hash");
        d.RemoteN = old + 1;
        d.RemoteCommitTxId = d.RemoteCommits.Single(c => c.Value.N == old + 1).Key;
    }

    private async Task SignAndSendCommitmentAsync(PqlnSnapshot snap)
    {
        var n = Data.RemoteN + 1;
        var (tx, signature, htlcSigs) = await SignRemoteCommitmentAsync(n, snap, RemoteRevHash(n));
        RecordRemoteCommit(tx, n, snap);
        Save();
        var sigs = new JsonObject();
        foreach (var (id, sig) in htlcSigs)
            sigs[id] = sig;
        await SendAsync(new JsonObject
        {
            ["type"] = "commitment_signed",
            ["sig"] = Convert.ToHexStringLower(signature),
            ["htlc_sigs"] = sigs
        });
    }

    private async Task AcceptCommitmentAndRevokeAsync(PqlnSnapshot snap, JsonObject commitmentSigned)
    {
        var d = Data;
        var n = d.LocalN + 1;
        var htlcSigs = (commitmentSigned["htlc_sigs"] as JsonObject ?? [])
            .ToDictionary(p => p.Key, p => p.Value!.GetValue<string>());
        var tx = VerifyLocalCommitment(n, snap, Str(commitmentSigned, "sig"), htlcSigs);
        SetLocalCommit(n, snap, Str(commitmentSigned, "sig"), htlcSigs, tx);
        d.Snap = snap.Clone();
        Save();

        // Our commitment n is stored with the peer's signatures: only now is n - 1 revoked.
        await SendAsync(new JsonObject
        {
            ["type"] = "revoke_and_ack",
            ["secret"] = Convert.ToHexStringLower(Keys.PerCommitmentSecret(n - 1)),
            ["next_revocation_hash"] = Convert.ToHexStringLower(Keys.RevocationHash(n + 1))
        });
    }

    private async Task ProposeRoundAsync(List<JsonObject> updates)
    {
        if (Data.State != PqlnChannelStates.Normal)
            throw new PqlnProtocolException($"channel is {Data.State}");

        var snap = Data.Snap!.Clone();
        foreach (var update in updates)
            ApplyUpdate(snap, update, Me);
        foreach (var update in updates)
            await SendAsync(update.DeepClone().AsObject());

        await SignAndSendCommitmentAsync(snap);
        ProcessRevokeAndAck(await ReceiveAsync("revoke_and_ack"));
        Save();
        await AcceptCommitmentAndRevokeAsync(snap, await ReceiveAsync("commitment_signed"));
        await AfterRoundAsync(updates, Me);
    }

    private async Task RespondRoundAsync(JsonObject first)
    {
        if (Data.State != PqlnChannelStates.Normal)
            throw new PqlnProtocolException($"channel is {Data.State}");

        var updates = new List<JsonObject> { first };
        JsonObject message;
        while (true)
        {
            message = await ReceiveAsync("update_add_htlc", "update_fulfill_htlc", "update_fail_htlc", "commitment_signed");
            if (Str(message, "type") == "commitment_signed")
                break;

            updates.Add(message);
        }

        var snap = Data.Snap!.Clone();
        foreach (var update in updates)
            ApplyUpdate(snap, update, Them);

        await AcceptCommitmentAndRevokeAsync(snap, message);
        await SignAndSendCommitmentAsync(snap);
        ProcessRevokeAndAck(await ReceiveAsync("revoke_and_ack"));
        Save();
        await AfterRoundAsync(updates, Them);
    }

    /// <summary>What a finished round means for payments and invoices.</summary>
    private async Task AfterRoundAsync(List<JsonObject> updates, string proposer)
    {
        foreach (var update in updates)
        {
            if (proposer != Them)
                continue;

            switch (Str(update, "type"))
            {
                case "update_fulfill_htlc":
                    _node.PaymentSettled(Str(update, "payment_hash"), Str(update, "preimage"));
                    break;
                case "update_fail_htlc":
                    _node.PaymentFailed(Str(update, "payment_hash"));
                    break;
                case "update_add_htlc":
                    await OnIncomingHtlcAsync(update);
                    break;
            }
        }

        Save();
    }

    private async Task OnIncomingHtlcAsync(JsonObject add)
    {
        var paymentHash = Str(add, "payment_hash");
        var id = Long(add, "id");
        var invoice = _node.FindInvoice(paymentHash);
        var height = await Rpc.GetBlockCountAsync();
        JsonObject settle;
        if (invoice is { Hold: true })
        {
            invoice.Status = "held";
            invoice.HeldChannelId = Data.ChannelId;
            invoice.HeldHtlcId = id;
            _node.SaveInvoices();
            return;
        }

        if (invoice is not null && Long(add, "amount_msat") >= invoice.AmountMsat
                                && Long(add, "cltv_expiry") >= height + MinFinalCltv)
        {
            settle = new JsonObject { ["type"] = "update_fulfill_htlc", ["id"] = id, ["preimage"] = invoice.Preimage };
            invoice.Status = "paid";
            _node.SaveInvoices();
        }
        else
        {
            settle = new JsonObject { ["type"] = "update_fail_htlc", ["id"] = id };
        }

        // After this round: a command of our own, as py-pqln queues its "settle".
        _ = RunAsync(async () =>
        {
            await ProposeRoundAsync([settle]);
            return null;
        });
    }

    /// <summary>Offers an HTLC and runs the round; returns the HTLC id.</summary>
    public async Task<JsonNode?> PayAsync(long amountMsat, string paymentHash, int cltvExpiry)
    {
        var id = Data.Snap!.NextHtlcId;
        await ProposeRoundAsync([
            new JsonObject
            {
                ["type"] = "update_add_htlc",
                ["id"] = id,
                ["amount_msat"] = amountMsat,
                ["payment_hash"] = paymentHash,
                ["cltv_expiry"] = cltvExpiry
            }
        ]);
        return id;
    }

    /// <summary>Settles a held HTLC with the invoice's preimage, or fails it.</summary>
    public async Task<JsonNode?> SettleHeldAsync(long htlcId, string? preimage)
    {
        await ProposeRoundAsync([
            preimage is null
                ? new JsonObject { ["type"] = "update_fail_htlc", ["id"] = htlcId }
                : new JsonObject { ["type"] = "update_fulfill_htlc", ["id"] = htlcId, ["preimage"] = preimage }
        ]);
        return null;
    }

    // ------------------------------------------------------------------ cooperative close

    public async Task<JsonNode?> CloseAsync(string leaf)
    {
        var d = Data;
        if (leaf is not ("pqc" or "ecc"))
            throw new PqlnProtocolException("the closing leaf is pqc or ecc");
        if (d.State != PqlnChannelStates.Normal || d.Snap!.Htlcs.Count > 0)
            throw new PqlnProtocolException("close needs a NORMAL channel without HTLCs");

        d.Shutdown = new Dictionary<string, string> { [Me] = await _node.WalletScriptAsync() };
        d.State = PqlnChannelStates.Shutdown;
        Save();
        await SendAsync(new JsonObject { ["type"] = "shutdown", ["scriptpubkey"] = d.Shutdown[Me] });
        var shutdown = await ReceiveAsync("shutdown");
        d.Shutdown[Them] = ShutdownScript(shutdown);
        var fee = Tx.ClosingFee(leaf);
        var tx = Tx.ClosingTx(fee);
        var signature = await ClosingSignAsync(tx, leaf);
        Save();
        await SendAsync(new JsonObject
        {
            ["type"] = "closing_signed",
            ["fee_sat"] = fee,
            ["leaf"] = leaf,
            ["sig"] = Convert.ToHexStringLower(signature)
        });
        var closingSigned = await ReceiveAsync("closing_signed");
        return await FinishCloseAsync(tx, leaf, signature, HexOf(Str(closingSigned, "sig")));
    }

    private async Task RespondCloseAsync(JsonObject shutdown)
    {
        var d = Data;
        if (d.State != PqlnChannelStates.Normal || d.Snap!.Htlcs.Count > 0)
            throw new PqlnProtocolException("cannot close with HTLCs");

        d.Shutdown = new Dictionary<string, string>
        {
            [Them] = ShutdownScript(shutdown),
            [Me] = await _node.WalletScriptAsync()
        };
        d.State = PqlnChannelStates.Shutdown;
        Save();
        await SendAsync(new JsonObject { ["type"] = "shutdown", ["scriptpubkey"] = d.Shutdown[Me] });
        var closingSigned = await ReceiveAsync("closing_signed");
        var leaf = Str(closingSigned, "leaf");
        if (leaf is not ("pqc" or "ecc"))
            throw new PqlnProtocolException("the closing leaf is pqc or ecc");
        if (leaf == "ecc" && !_node.Options.AllowEccClose)
            throw new PqlnProtocolException("a close through the P-521 leaf is not accepted from a peer here");

        var fee = Tx.ClosingFee(leaf);
        if (Long(closingSigned, "fee_sat") != fee)
            throw new PqlnProtocolException($"closing fee {closingSigned["fee_sat"]}, expected {fee}");

        var tx = Tx.ClosingTx(fee);
        var theirs = HexOf(Str(closingSigned, "sig"));
        if (!ClosingVerify(tx, leaf, theirs))
            throw new PqlnProtocolException("bad closing signature");

        var signature = await ClosingSignAsync(tx, leaf);
        await FinishCloseAsync(tx, leaf, signature, theirs);
        await SendAsync(new JsonObject
        {
            ["type"] = "closing_signed",
            ["fee_sat"] = fee,
            ["leaf"] = leaf,
            ["sig"] = Convert.ToHexStringLower(signature)
        });
    }

    private static string ShutdownScript(JsonObject shutdown)
    {
        var script = HexOf(Str(shutdown, "scriptpubkey"));
        if (script.Length is < 4 or > 42)
            throw new PqlnProtocolException("bad shutdown script");

        return Convert.ToHexStringLower(script);
    }

    private async Task<byte[]> ClosingSignAsync(Transaction tx, string leaf)
    {
        var sighash = Tx.ClosingSighash(tx, leaf);
        return leaf == "pqc" ? await Keys.SignPqcAsync("funding", sighash, _node.Stopping) : Keys.SignEcc("funding_ecc", sighash);
    }

    private bool ClosingVerify(Transaction tx, string leaf, byte[] signature)
    {
        var sighash = Tx.ClosingSighash(tx, leaf);
        return leaf == "pqc"
                   ? Keys.VerifyPqc(Tx.Pub(false, "funding"), sighash, signature)
                   : Keys.VerifyEcc(Tx.Pub(false, "funding_ecc"), sighash, signature);
    }

    private async Task<JsonNode?> FinishCloseAsync(Transaction tx, string leaf, byte[] localSig, byte[] remoteSig)
    {
        if (!ClosingVerify(tx, leaf, remoteSig))
            throw new PqlnProtocolException("bad closing signature");

        PqlnTransactions.SetWitness(tx, 0, Tx.FundingWitness(localSig, remoteSig), Tx.Funding(), leaf);
        var txId = await BroadcastAsync(tx, [Tx.FundingTxOut()], "closing");
        Data.State = PqlnChannelStates.Closing;
        Data.ClosingTxId = txId;
        Save();
        return new JsonObject { ["closing_txid"] = txId, ["leaf"] = leaf, ["vsize"] = tx.GetVirtualSize() };
    }

    /// <summary>
    /// Checks a transaction with the library's P2MR verifier (every input whose spent output is given), then hands
    /// it to bitcoind. A transaction bitcoind already has counts as broadcast.
    /// </summary>
    private async Task<string> BroadcastAsync(Transaction tx, TxOut[] spent, string what)
    {
        for (var i = 0; i < tx.Inputs.Count; i++)
        {
            var error = _node.Verifier.Verify(tx, i, spent, standard: true);
            if (error != P2mrSpendError.None)
                throw new InvalidOperationException($"our {what} does not verify: input {i}: {error}");
        }

        var txId = tx.GetHash().ToString();
        try
        {
            await Rpc.CallAsync("sendrawtransaction", tx.ToHex());
        }
        catch (BitcoinRpcException e) when (e.Code == -27 || e.Message.Contains("already", StringComparison.Ordinal))
        {
            return txId;
        }

        _node.Log($"broadcast {what} {txId} ({tx.GetVirtualSize()} vB)");
        Data.Broadcasts.Add(new PqlnBroadcast { What = what, TxId = txId, VSize = tx.GetVirtualSize() });
        return txId;
    }

    // ------------------------------------------------------------------ unilateral

    /// <summary>Our commitment from a stored one, with both signatures. It signs: call only to broadcast.</summary>
    private async Task<Transaction> SignedLocalCommitmentAsync(PqlnLocalCommit commit)
    {
        var (tx, _) = Tx.Commitment(true, commit.N, commit.Snap, Keys.RevocationHash(commit.N));
        var localSig = await Keys.SignPqcAsync("funding", Tx.CommitmentSighash(tx), _node.Stopping);
        PqlnTransactions.SetWitness(tx, 0, Tx.FundingWitness(localSig, HexOf(commit.Sig)), Tx.Funding(), "pqc");
        return tx;
    }

    public async Task<JsonNode?> ForceCloseAsync()
    {
        var commit = Data.LocalCommit ?? throw new PqlnProtocolException("no commitment to broadcast");
        var tx = await SignedLocalCommitmentAsync(commit);
        var txId = await BroadcastAsync(tx, [Tx.FundingTxOut()], $"commitment {commit.N}");
        Data.State = PqlnChannelStates.ForceClosing;
        Save();
        return new JsonObject { ["txid"] = txId, ["n"] = commit.N, ["vsize"] = tx.GetVirtualSize() };
    }

    /// <summary>
    /// Broadcasts our REVOKED commitment <paramref name="n"/>, which gives the peer everything. It exists only so a
    /// test can watch the peer's penalty; the node refuses it outside regtest.
    /// </summary>
    public async Task<JsonNode?> CheatAsync(long n)
    {
        if (_node.Options.Network != "regtest")
            throw new PqlnProtocolException("cheat is a regtest test command");
        if (!Data.LocalHistory.TryGetValue(Key(n), out var commit))
            throw new PqlnProtocolException($"no commitment {n}");

        var tx = await SignedLocalCommitmentAsync(commit);
        var txId = await BroadcastAsync(tx, [Tx.FundingTxOut()], $"REVOKED commitment {n}");
        Data.State = PqlnChannelStates.ForceClosing;
        Save();
        return new JsonObject { ["txid"] = txId, ["n"] = n, ["vsize"] = tx.GetVirtualSize() };
    }

    /// <summary>The funding output is spent by <paramref name="txHex"/>: classify the close and plan what to claim.</summary>
    public async Task<JsonNode?> FundingSpentAsync(string txHex)
    {
        var d = Data;
        var tx = PqlnTransactions.Parse(txHex);
        var txId = tx.GetHash().ToString();
        if (d.SpendingTxId == txId)
            return null;

        d.SpendingTxId = txId;
        _node.Log($"funding of {Short} spent by {txId}");
        var local = d.LocalHistory.Values.FirstOrDefault(c => c.TxId == txId);
        d.RemoteCommits.TryGetValue(txId, out var remote);
        if (local is not null)
        {
            d.CloseKind = "local_commitment";
            PlanLocalCommitment(local, txId);
        }
        else if (remote is not null && d.RemoteSecrets.ContainsKey(Key(remote.N)))
        {
            d.CloseKind = "revoked_remote_commitment";
            await PenalizeAsync(remote, txId);
        }
        else if (remote is not null)
        {
            d.CloseKind = "remote_commitment";
            PlanRemoteCommitment(remote, txId);
        }
        else
        {
            d.CloseKind = "cooperative";
            d.State = PqlnChannelStates.Closed;
        }

        Save();
        return null;
    }

    private void PlanLocalCommitment(PqlnLocalCommit commit, string txId)
    {
        var (tx, outputs) = Tx.Commitment(true, commit.N, commit.Snap, Keys.RevocationHash(commit.N));
        if (tx.GetHash().ToString() != txId)
            throw new InvalidOperationException("our stored commitment does not rebuild to its id");

        for (var i = 0; i < outputs.Count; i++)
        {
            var output = outputs[i];
            if (output.Kind == "to_local")
            {
                Data.Jobs.Add(new PqlnJob { Kind = "local_delayed", Parent = txId, Vout = i, N = commit.N, Csv = Data.LocalDelay });
            }
            else if (output.Htlc is { } htlc)
            {
                if (htlc.Offerer == Me)
                    Data.Jobs.Add(new PqlnJob { Kind = "htlc_tx", Parent = txId, Vout = i, N = commit.N, HtlcId = htlc.Id, Cltv = htlc.CltvExpiry });
                else if (Data.Preimages.ContainsKey(htlc.PaymentHash) || _node.FindInvoice(htlc.PaymentHash) is not null)
                    Data.Jobs.Add(new PqlnJob { Kind = "htlc_tx", Parent = txId, Vout = i, N = commit.N, HtlcId = htlc.Id });
            }
        }
    }

    private void PlanRemoteCommitment(PqlnRemoteCommit commit, string txId)
    {
        var (tx, outputs) = Tx.Commitment(false, commit.N, commit.Snap, Convert.FromHexString(commit.RevHash));
        if (tx.GetHash().ToString() != txId)
            throw new InvalidOperationException("the peer's commitment does not rebuild to its id");

        for (var i = 0; i < outputs.Count; i++)
        {
            var output = outputs[i];
            if (output.Kind == "to_remote")
                Data.Jobs.Add(new PqlnJob { Kind = "remote_to_us", Parent = txId, Vout = i, RcN = commit.N });
            else if (output.Htlc is { } htlc)
                Data.Jobs.Add(htlc.Offerer == Me
                                  ? new PqlnJob { Kind = "remote_htlc_timeout", Parent = txId, Vout = i, RcN = commit.N, Cltv = htlc.CltvExpiry }
                                  : new PqlnJob { Kind = "remote_htlc_success", Parent = txId, Vout = i, RcN = commit.N });
        }

        Data.State = PqlnChannelStates.Closing;
    }

    /// <summary>
    /// The peer broadcast a commitment it revoked: take every output, our balance through our payment key and the
    /// rest through the revocation leaves with the secret it gave us.
    /// </summary>
    private async Task PenalizeAsync(PqlnRemoteCommit commit, string txId)
    {
        var secret = Convert.FromHexString(Data.RemoteSecrets[Key(commit.N)]);
        var (tx, outputs) = Tx.Commitment(false, commit.N, commit.Snap, Convert.FromHexString(commit.RevHash));
        if (tx.GetHash().ToString() != txId)
            throw new InvalidOperationException("the revoked commitment does not rebuild to its id");

        var inputs = new List<PqlnSweepInput>();
        for (var i = 0; i < outputs.Count; i++)
            inputs.Add(outputs[i].Kind == "to_remote"
                           ? new PqlnSweepInput(txId, i, tx.Outputs[i], outputs[i].Tree, "pqc", "payment",
                                                PqlnTransactions.SequenceRbf, [])
                           : new PqlnSweepInput(txId, i, tx.Outputs[i], outputs[i].Tree, "revoke", "revocation",
                                                PqlnTransactions.SequenceRbf, [secret]));

        Data.PenaltyTxId = await SweepAsync(inputs, $"penalty for revoked commitment {commit.N}");
        Data.State = PqlnChannelStates.Closed;
    }

    /// <summary>Builds, signs (one one-time key per input), checks and broadcasts a sweep to our wallet.</summary>
    private async Task<string> SweepAsync(IReadOnlyList<PqlnSweepInput> inputs, string what)
    {
        var destination = Convert.FromHexString(await _node.WalletScriptAsync());
        var (tx, sighashes) = PqlnTransactions.BuildSweep(inputs, destination, Data.FeeRate, Data.DustLimit);
        for (var i = 0; i < inputs.Count; i++)
        {
            var signature = await Keys.SignPqcAsync(inputs[i].Role, sighashes[i], _node.Stopping);
            PqlnTransactions.SetWitness(tx, i, [signature, .. inputs[i].Top], inputs[i].Tree, inputs[i].LeafName);
        }

        return await BroadcastAsync(tx, inputs.Select(i => i.TxOut).ToArray(), what);
    }

    /// <summary>Runs every job whose parent is confirmed and whose CSV or CLTV lock has passed.</summary>
    public async Task<JsonNode?> TickAsync(int height)
    {
        TickPending = false;
        var changed = false;
        foreach (var job in Data.Jobs.ToList())
        {
            if (job.Done)
                continue;

            var confirmations = await Rpc.ConfirmationsAsync(job.Parent);
            if (confirmations >= 1 && !await Rpc.IsUnspentAsync(job.Parent, job.Vout))
            {
                job.Done = true;
                job.Note = "spent by another transaction";
                changed = true;
                continue;
            }

            if (confirmations < Math.Max(1, job.Csv) || height < job.Cltv)
                continue;

            try
            {
                job.TxId = await RunJobAsync(job);
                job.Done = true;
                changed = true;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _node.Log($"job {job.Kind}: {e.GetType().Name}: {e.Message}");
            }
        }

        if (changed)
        {
            if (Data.Jobs.All(j => j.Done) && Data.State is PqlnChannelStates.ForceClosing or PqlnChannelStates.Closing)
                Data.State = PqlnChannelStates.Closed;
            Save();
        }

        return null;
    }

    private async Task<string> RunJobAsync(PqlnJob job)
    {
        var d = Data;
        switch (job.Kind)
        {
            case "local_delayed":
                return await SweepLocalDelayedAsync(job);
            case "htlc_tx":
                return await BroadcastHtlcTxAsync(job);
            case "htlc_out":
                return await SweepHtlcOutputAsync(job);
        }

        var commit = d.RemoteCommits.Values.First(c => c.N == job.RcN);
        var (tx, outputs) = Tx.Commitment(false, commit.N, commit.Snap, Convert.FromHexString(commit.RevHash));
        var output = outputs[job.Vout];
        switch (job.Kind)
        {
            case "remote_to_us":
                return await SweepAsync([
                    new PqlnSweepInput(job.Parent, job.Vout, tx.Outputs[job.Vout], output.Tree, "pqc", "payment",
                                       PqlnTransactions.SequenceRbf, [])
                ], "to_remote sweep");
            case "remote_htlc_success":
                var preimage = Preimage(output.Htlc!.PaymentHash) ?? throw new InvalidOperationException("no preimage");
                return await SweepAsync([
                    new PqlnSweepInput(job.Parent, job.Vout, tx.Outputs[job.Vout], output.Tree, "success", "htlc",
                                       PqlnTransactions.SequenceRbf, [preimage])
                ], "HTLC claim with preimage");
            case "remote_htlc_timeout":
                return await SweepAsync([
                    new PqlnSweepInput(job.Parent, job.Vout, tx.Outputs[job.Vout], output.Tree, "timeout", "htlc",
                                       PqlnTransactions.SequenceRbf, [], job.Cltv)
                ], "HTLC timeout claim");
            default:
                throw new InvalidOperationException($"unknown job {job.Kind}");
        }
    }

    private async Task<string> SweepLocalDelayedAsync(PqlnJob job)
    {
        var commit = Data.LocalHistory[Key(job.N)];
        var (tx, outputs) = Tx.Commitment(true, commit.N, commit.Snap, Keys.RevocationHash(commit.N));
        return await SweepAsync([
            new PqlnSweepInput(job.Parent, job.Vout, tx.Outputs[job.Vout], outputs[job.Vout].Tree, "delayed", "delayed",
                               (uint)Data.LocalDelay, [])
        ], "to_local sweep");
    }

    /// <summary>Our HTLC-timeout or HTLC-success transaction, with the peer's stored signature and ours.</summary>
    private async Task<string> BroadcastHtlcTxAsync(PqlnJob job)
    {
        var commit = Data.LocalHistory[Key(job.N)];
        var revocationHash = Keys.RevocationHash(commit.N);
        var (tx, outputs) = Tx.Commitment(true, commit.N, commit.Snap, revocationHash);
        var htlcTx = Tx.HtlcTxs(true, tx, outputs, revocationHash)[job.HtlcId];
        var remoteSig = HexOf(commit.HtlcSigs[Key(job.HtlcId)]);
        byte[][] top = [];
        if (!htlcTx.Offered)
            top = [Preimage(htlcTx.Htlc.PaymentHash) ?? throw new InvalidOperationException("no preimage")];

        var localSig = await Keys.SignPqcAsync("htlc", PqlnTransactions.HtlcSighash(htlcTx), _node.Stopping);
        // timeout: <holder> CHECKSIGVERIFY <remote> CHECKSIG; success: the same after the preimage check.
        PqlnTransactions.SetWitness(htlcTx.Tx, 0, [remoteSig, localSig, .. top], htlcTx.Leaf, htlcTx.ControlBlock);
        var txId = await BroadcastAsync(htlcTx.Tx, [htlcTx.Spent],
                                        (htlcTx.Offered ? "HTLC-timeout" : "HTLC-success") + $" for HTLC {job.HtlcId}");
        Data.Jobs.Add(new PqlnJob { Kind = "htlc_out", Parent = txId, N = commit.N, Csv = Data.LocalDelay });
        return txId;
    }

    private async Task<string> SweepHtlcOutputAsync(PqlnJob job)
    {
        var tree = Tx.DelayedTree(true, Keys.RevocationHash(job.N));
        var parent = PqlnTransactions.Parse(await Rpc.GetRawTransactionAsync(job.Parent));
        return await SweepAsync([
            new PqlnSweepInput(job.Parent, 0, parent.Outputs[0], tree, "delayed", "delayed", (uint)Data.LocalDelay, [])
        ], "HTLC output sweep");
    }

    private byte[]? Preimage(string paymentHash)
    {
        var hex = Data.Preimages.GetValueOrDefault(paymentHash) ?? _node.FindInvoice(paymentHash)?.Preimage;
        return hex is null ? null : Convert.FromHexString(hex);
    }

    // ------------------------------------------------------------------ summary

    public async Task<JsonObject> SummaryAsync()
    {
        var d = Data;
        var snap = d.Snap ?? new PqlnSnapshot();
        JsonNode? counters = null;
        if (_keys is not null)
            counters = JsonSerializer.SerializeToNode(await _keys.CountersAsync(_node.Stopping));

        return new JsonObject
        {
            ["channel_id"] = d.ChannelId,
            ["peer_id"] = d.PeerId,
            ["state"] = d.State,
            ["is_opener"] = d.IsOpener,
            ["capacity_sat"] = d.FundingSat,
            ["local_msat"] = snap.Balance(Me),
            ["remote_msat"] = snap.Balance(Them),
            ["htlcs"] = JsonSerializer.SerializeToNode(snap.Htlcs),
            ["local_n"] = d.LocalN,
            ["remote_n"] = d.RemoteN,
            ["funding"] = $"{d.FundingTxId}:{d.FundingVout}",
            ["local_commit_txid"] = d.LocalCommit?.TxId,
            ["closing_txid"] = d.ClosingTxId,
            ["spending_txid"] = d.SpendingTxId,
            ["close_kind"] = d.CloseKind,
            ["penalty_txid"] = d.PenaltyTxId,
            ["jobs"] = new JsonArray(d.Jobs.Select(j => (JsonNode?)new JsonObject
            {
                ["kind"] = j.Kind,
                ["parent"] = j.Parent,
                ["vout"] = j.Vout,
                ["done"] = j.Done,
                ["txid"] = j.TxId,
                ["note"] = j.Note
            }).ToArray()),
            ["broadcasts"] = new JsonArray(d.Broadcasts.Select(b => (JsonNode?)new JsonObject
            {
                ["what"] = b.What,
                ["txid"] = b.TxId,
                ["vsize"] = b.VSize
            }).ToArray()),
            ["shrincs_counters"] = counters
        };
    }

    /// <summary>The funding output as the chain must show it before we send <c>channel_ready</c>.</summary>
    public (byte[] Script, long Amount) ExpectedFunding() => (Tx.Funding().ScriptPubKey, Data.FundingSat);

    // ------------------------------------------------------------------ JSON helpers

    private static string Key(long n) => n.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Str(JsonObject message, string name) =>
        message[name] is JsonValue value && value.GetValueKind() == JsonValueKind.String
                                         && value.TryGetValue<string>(out var text)
            ? text
            : throw new PqlnProtocolException($"missing {name}");

    private static long Long(JsonObject message, string name) =>
        message[name] is JsonValue value && value.GetValueKind() == JsonValueKind.Number
                                         && long.TryParse(value.ToJsonString(), System.Globalization.NumberStyles.AllowLeadingSign,
                                                          System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? number
            : throw new PqlnProtocolException($"missing {name}");

    private static int Int(JsonObject message, string name) => checked((int)Long(message, name));

    private static string Hex32(JsonObject message, string name) => Convert.ToHexStringLower(HexOf(Str(message, name), 32));

    private static byte[] HexOf(string? hex, int? length = null)
    {
        try
        {
            var bytes = Convert.FromHexString(hex ?? throw new FormatException());
            if (length is not null && bytes.Length != length)
                throw new FormatException();

            return bytes;
        }
        catch (FormatException)
        {
            throw new PqlnProtocolException("bad hex field");
        }
    }

    private static JsonObject KeysNode(Dictionary<string, string> keys)
    {
        var node = new JsonObject();
        foreach (var (role, key) in keys)
            node[role] = key;

        return node;
    }
}