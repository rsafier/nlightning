using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NLightning.P2mrProbe;

using Domain.Protocol.Constants;
using Infrastructure.Bitcoin.P2mr;

/// <summary>
/// The two public services of SHRINCSNET the probe talks to: the explorer's Esplora-compatible REST API and the
/// proof-of-work gated faucet. No local bitcoind is involved. Everything they return is data, checked before use.
/// </summary>
internal sealed class ShrincsNetClient : IDisposable
{
    private const int MaxFaucetBits = 28;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(120) };
    private readonly string _esplora;
    private readonly string _faucet;

    public ShrincsNetClient(string? esploraUrl, string? faucetUrl)
    {
        _esplora = (esploraUrl ?? ShrincsNetConstants.EsploraApiUrl).TrimEnd('/');
        _faucet = (faucetUrl ?? ShrincsNetConstants.FaucetUrl).TrimEnd('/');
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("p2mr-probe/1.0");
        _http.MaxResponseContentBufferSize = 4 * 1024 * 1024;
    }

    public async Task<int> GetTipHeightAsync(CancellationToken ct) =>
        int.Parse(await _http.GetStringAsync($"{_esplora}/blocks/tip/height", ct));

    /// <summary>
    /// The unspent outputs the explorer's address index lists for an address (slow or unavailable at times: the
    /// wallet keeps its own record and uses this only to find outputs it does not know).
    /// </summary>
    public async Task<List<P2mrCoin>> ScanAddressAsync(string address, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await _http.GetStringAsync($"{_esplora}/address/{address}/utxo", ct));
        var coins = new List<P2mrCoin>();
        foreach (var utxo in document.RootElement.EnumerateArray())
            coins.Add(new P2mrCoin(CheckTxId(utxo.GetProperty("txid").GetString()),
                                   utxo.GetProperty("vout").GetUInt32(), utxo.GetProperty("value").GetInt64()));

        return coins;
    }

    /// <summary>The unspent outputs the address index lists, mempool included, with their confirmation state.</summary>
    public async Task<List<(P2mrCoin Coin, bool Confirmed)>> ListUnspentAsync(string address, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await _http.GetStringAsync($"{_esplora}/address/{address}/utxo", ct));
        var coins = new List<(P2mrCoin, bool)>();
        foreach (var utxo in document.RootElement.EnumerateArray())
            coins.Add((new P2mrCoin(CheckTxId(utxo.GetProperty("txid").GetString()), utxo.GetProperty("vout").GetUInt32(),
                                    utxo.GetProperty("value").GetInt64()),
                       utxo.GetProperty("status").GetProperty("confirmed").GetBoolean()));

        return coins;
    }

    /// <summary>
    /// Whether any transaction touched the address, and the witnesses (each a list of hex elements) of the inputs
    /// that spent <paramref name="scriptPubKeyHex"/>, over at most <paramref name="maxPages"/> pages of its history.
    /// </summary>
    public async Task<(bool HasHistory, List<List<string>> SpendWitnesses)> GetAddressHistoryAsync(
        string address, string scriptPubKeyHex, CancellationToken ct, int maxPages = 20)
    {
        using var summary = JsonDocument.Parse(await _http.GetStringAsync($"{_esplora}/address/{address}", ct));
        var count = summary.RootElement.GetProperty("chain_stats").GetProperty("tx_count").GetInt64()
                  + summary.RootElement.GetProperty("mempool_stats").GetProperty("tx_count").GetInt64();
        var witnesses = new List<List<string>>();
        if (count == 0)
            return (false, witnesses);

        var url = $"{_esplora}/address/{address}/txs";
        for (var page = 0; page < maxPages; page++)
        {
            using var document = JsonDocument.Parse(await _http.GetStringAsync(url, ct));
            string? lastConfirmed = null;
            var confirmed = 0;
            foreach (var transaction in document.RootElement.EnumerateArray())
            {
                if (transaction.GetProperty("status").GetProperty("confirmed").GetBoolean())
                {
                    confirmed++;
                    lastConfirmed = CheckTxId(transaction.GetProperty("txid").GetString());
                }

                foreach (var input in transaction.GetProperty("vin").EnumerateArray())
                {
                    if (!input.TryGetProperty("prevout", out var prevout) || prevout.ValueKind != JsonValueKind.Object
                     || prevout.GetProperty("scriptpubkey").GetString() != scriptPubKeyHex
                     || !input.TryGetProperty("witness", out var witness))
                        continue;

                    witnesses.Add(witness.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToList());
                }
            }

            // Esplora pages confirmed history 25 at a time.
            if (confirmed < 25 || lastConfirmed is null)
                break;

            url = $"{_esplora}/address/{address}/txs/chain/{lastConfirmed}";
        }

        return (true, witnesses);
    }

    /// <summary>Whether an output is spent, by a confirmed or an unconfirmed transaction.</summary>
    public async Task<bool> IsSpentAsync(P2mrCoin coin, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(
            await _http.GetStringAsync($"{_esplora}/tx/{CheckTxId(coin.TxId)}/outspends", ct));
        return document.RootElement[(int)coin.Vout].GetProperty("spent").GetBoolean();
    }

    public async Task<bool> IsConfirmedAsync(string txId, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(
            await _http.GetStringAsync($"{_esplora}/tx/{CheckTxId(txId)}/status", ct));
        return document.RootElement.GetProperty("confirmed").GetBoolean();
    }

    private static string CheckTxId(string? txId) =>
        txId is { Length: 64 } && txId.All(char.IsAsciiHexDigit)
            ? txId.ToLowerInvariant()
            : throw new InvalidOperationException("Not a transaction id");

    /// <summary>The raw transaction, to check that an output the explorer lists really pays our script.</summary>
    public async Task<byte[]> GetTransactionAsync(string txId, CancellationToken ct) =>
        Convert.FromHexString((await _http.GetStringAsync($"{_esplora}/tx/{CheckTxId(txId)}/hex", ct)).Trim());

    public async Task<string> GetTransactionStatusAsync(string txId, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"{_esplora}/tx/{CheckTxId(txId)}/status", ct);
        if (!response.IsSuccessStatusCode)
            return "unknown to the explorer";

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return document.RootElement.GetProperty("confirmed").GetBoolean()
                   ? $"confirmed at height {document.RootElement.GetProperty("block_height").GetInt32()}"
                   : "in the mempool";
    }

    /// <summary>The explorer's half-hour fee rate in sat/vB, at least 1.</summary>
    public async Task<decimal> GetFeeRateAsync(CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await _http.GetStringAsync($"{_esplora}/v1/fees/recommended", ct));
        var rate = document.RootElement.GetProperty("halfHourFee").GetDecimal();
        return Math.Clamp(rate, 1m, 100m);
    }

    public async Task<bool> IsTripwireTrippedAsync(CancellationToken ct)
    {
        using var document = JsonDocument.Parse(await _http.GetStringAsync($"{_esplora}/v1/p2mr/tripwire", ct));
        return document.RootElement.GetProperty("tripped").GetBoolean();
    }

    public async Task<string> BroadcastAsync(byte[] transaction, CancellationToken ct)
    {
        using var content = new StringContent(Convert.ToHexStringLower(transaction), Encoding.ASCII, "text/plain");
        using var response = await _http.PostAsync($"{_esplora}/tx", content, ct);
        var body = (await response.Content.ReadAsStringAsync(ct)).Trim();
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"The explorer refused the transaction ({(int)response.StatusCode}): {body}");

        return body;
    }

    /// <summary>
    /// Claims coins from the faucet: fetches a challenge, finds a nonce whose
    /// <c>sha256("challenge:nonce")</c> has the asked number of leading zero bits, and claims.
    /// </summary>
    public async Task<string> ClaimFaucetAsync(string address, long sats, CancellationToken ct)
    {
        using var challengeDocument = JsonDocument.Parse(await _http.GetStringAsync($"{_faucet}/api/challenge", ct));
        var challenge = challengeDocument.RootElement.GetProperty("challenge").GetString()!;
        var bits = challengeDocument.RootElement.GetProperty("bits").GetInt32();
        if (bits is < 0 or > MaxFaucetBits)
            throw new InvalidOperationException($"The faucet asks for {bits} bits of work: more than this tool does");

        var nonce = SolveProofOfWork(challenge, bits, ct);
        using var request = new StringContent(JsonSerializer.Serialize(new { address, sats, challenge, nonce }),
                                              Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync($"{_faucet}/api/claim", request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"The faucet refused the claim ({(int)response.StatusCode}): {body.Trim()}");

        using var claim = JsonDocument.Parse(body);
        return CheckTxId(claim.RootElement.GetProperty("txid").GetString());
    }

    internal static string SolveProofOfWork(string challenge, int bits, CancellationToken ct)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        for (ulong nonce = 0; ; nonce++)
        {
            if ((nonce & 0xffff) == 0)
                ct.ThrowIfCancellationRequested();

            SHA256.HashData(Encoding.UTF8.GetBytes($"{challenge}:{nonce}"), digest);
            if (LeadingZeroBits(digest) >= bits)
                return nonce.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static int LeadingZeroBits(ReadOnlySpan<byte> digest)
    {
        var bits = 0;
        foreach (var value in digest)
        {
            if (value == 0)
            {
                bits += 8;
                continue;
            }

            return bits + System.Numerics.BitOperations.LeadingZeroCount(value) - 24;
        }

        return bits;
    }

    public void Dispose() => _http.Dispose();
}