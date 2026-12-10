using System.Security.Cryptography;
using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.Tests.P2mr.Wallet;

using Bitcoin.P2mr.Wallet;
using Domain.Onchain.P2mr;

/// <summary>
/// An in-memory chain source: outputs by script, a history of every script paid or spent, and the exposure a
/// broadcast spend's witness shows, read the way an indexer would.
/// </summary>
internal sealed class FakeP2mrChain : IP2mrChainSource
{
    private readonly Dictionary<string, (string Script, long Amount)> _unspent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, P2mrExposure> _history = new(StringComparer.Ordinal);
    private int _funded;

    public List<Transaction> Broadcasts { get; } = [];

    /// <summary>When set, a broadcast throws this instead of being accepted.</summary>
    public Exception? BroadcastFailure { get; set; }

    /// <summary>Pays an address from nowhere and returns the outpoint as <c>txid:vout</c>.</summary>
    public string Fund(string address, long amountSat)
    {
        Assert.True(P2mrAddress.TryDecode(address, out _, out var root));
        var script = Convert.ToHexStringLower(P2mrScripts.ScriptPubKey(root));
        var txId = Convert.ToHexStringLower(SHA256.HashData(BitConverter.GetBytes(++_funded)));
        _unspent[$"{txId}:0"] = (script, amountSat);
        _history.TryAdd(script, P2mrExposure.None);
        return $"{txId}:0";
    }

    public Task<P2mrAddressHistory> GetHistoryAsync(string address, byte[] scriptPubKey,
                                                    CancellationToken cancellationToken) =>
        Task.FromResult(_history.TryGetValue(Convert.ToHexStringLower(scriptPubKey), out var exposure)
                            ? new P2mrAddressHistory(true, exposure)
                            : new P2mrAddressHistory(false, P2mrExposure.None));

    public Task<IReadOnlyList<P2mrChainCoin>> GetUnspentAsync(string address, byte[] scriptPubKey,
                                                              CancellationToken cancellationToken)
    {
        var script = Convert.ToHexStringLower(scriptPubKey);
        IReadOnlyList<P2mrChainCoin> coins = _unspent.Where(u => u.Value.Script == script).Select(u =>
        {
            var parts = u.Key.Split(':');
            return new P2mrChainCoin(parts[0], uint.Parse(parts[1]), u.Value.Amount, true);
        }).ToList();
        return Task.FromResult(coins);
    }

    public Task BroadcastAsync(byte[] transaction, CancellationToken cancellationToken)
    {
        if (BroadcastFailure is not null)
            throw BroadcastFailure;

        var parsed = Transaction.Load(transaction, Network.RegTest);
        var txId = parsed.GetHash().ToString();
        if (Broadcasts.Any(b => b.GetHash() == parsed.GetHash()))
            return Task.CompletedTask;

        foreach (var input in parsed.Inputs)
        {
            var outPoint = $"{input.PrevOut.Hash}:{input.PrevOut.N}";
            if (!_unspent.Remove(outPoint, out var spent))
                throw new InvalidOperationException($"bad-txns-inputs-missingorspent {outPoint}");

            var pushes = input.WitScript.Pushes.ToList();
            var revealed = (pushes[^1][0] & P2mrConstants.LeafVersionMask) == P2mrConstants.LeafVersionEcc
                               ? P2mrExposure.EccLeafRevealed
                               : pushes[^2].Length > P2mrConstants.PqcKeyShrincsLen + 3
                                   ? P2mrExposure.HybridKeysRevealed
                                   : P2mrExposure.None;
            if (revealed > _history[spent.Script])
                _history[spent.Script] = revealed;
        }

        for (var i = 0; i < parsed.Outputs.Count; i++)
        {
            var script = Convert.ToHexStringLower(parsed.Outputs[i].ScriptPubKey.ToBytes());
            _unspent[$"{txId}:{i}"] = (script, parsed.Outputs[i].Value.Satoshi);
            _history.TryAdd(script, P2mrExposure.None);
        }

        Broadcasts.Add(parsed);
        return Task.CompletedTask;
    }
}