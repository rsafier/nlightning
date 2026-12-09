using System.Text.Json;
using NBitcoin;

namespace NLightning.P2mrProbe;

using Infrastructure.Bitcoin.P2mr;

/// <summary>
/// The wallet's own record of its unspent outputs (<c>coins.json</c>): the explorer's address index is not relied
/// on (it may be slow or absent), so outputs are learned from transactions the tool knows pay it (a faucet claim,
/// an imported transaction, its own change) and dropped when it spends them. Unlike the SHRINCS counter file this
/// one is safe to lose: <c>import</c> rebuilds it.
/// </summary>
internal sealed class ProbeCoins
{
    public const string FileName = "coins.json";

    private readonly string _path;
    private readonly List<P2mrCoin> _coins;

    private ProbeCoins(string path, List<P2mrCoin> coins)
    {
        _path = path;
        _coins = coins;
    }

    public IReadOnlyList<P2mrCoin> Coins => _coins;

    public static ProbeCoins Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var coins = File.Exists(path)
                        ? JsonSerializer.Deserialize<List<P2mrCoin>>(File.ReadAllText(path)) ?? []
                        : [];
        return new ProbeCoins(path, coins);
    }

    /// <summary>Adds every output of <paramref name="transaction"/> that pays <paramref name="scriptPubKey"/>.</summary>
    /// <returns>The number of outputs added.</returns>
    public int AddOutputsOf(Transaction transaction, byte[] scriptPubKey)
    {
        var txId = transaction.GetHash().ToString();
        var added = 0;
        for (var i = 0; i < transaction.Outputs.Count; i++)
        {
            var output = transaction.Outputs[i];
            if (!output.ScriptPubKey.ToBytes().AsSpan().SequenceEqual(scriptPubKey)
             || _coins.Any(c => c.TxId == txId && c.Vout == i))
                continue;

            _coins.Add(new P2mrCoin(txId, (uint)i, output.Value.Satoshi));
            added++;
        }

        return added;
    }

    public void Remove(IEnumerable<P2mrCoin> spent)
    {
        foreach (var coin in spent.ToList())
            _coins.RemoveAll(c => c.TxId == coin.TxId && c.Vout == coin.Vout);
    }

    public void Save()
    {
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_coins));
        File.Move(temporary, _path, overwrite: true);
    }
}
