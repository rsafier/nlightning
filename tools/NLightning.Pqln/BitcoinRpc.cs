using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NLightning.Pqln;

/// <summary>A bitcoind JSON-RPC error.</summary>
internal sealed class BitcoinRpcException : Exception
{
    public BitcoinRpcException(int code, string message) : base($"{code}: {message}")
    {
        Code = code;
    }

    public int Code { get; }
}

/// <summary>
/// A minimal bitcoind JSON-RPC client with cookie authentication, for the P2MR regtest node (or a SHRINCSNET node)
/// the peer runs against. The cookie is read for every call, as bitcoind rewrites it at each start.
/// </summary>
internal sealed class BitcoinRpc : IDisposable
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly string _cookiePath;
    private readonly string _walletUrl;
    private readonly string _baseUrl;
    private int _id;

    public BitcoinRpc(string dataDirectory, string network, int port, string? wallet)
    {
        var sub = network switch
        {
            "regtest" => "regtest",
            "signet" => "signet",
            _ => throw new ArgumentException($"Only regtest and signet are supported, not '{network}'")
        };
        _cookiePath = Path.Combine(dataDirectory, sub, ".cookie");
        _baseUrl = $"http://127.0.0.1:{port}/";
        _walletUrl = wallet is null ? _baseUrl : $"{_baseUrl}wallet/{wallet}";
    }

    /// <summary>Calls a wallet-scoped or node RPC method and returns its result.</summary>
    public async Task<JsonNode?> CallAsync(string method, params object?[] parameters)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "1.0",
            ["id"] = Interlocked.Increment(ref _id),
            ["method"] = method,
            ["params"] = new JsonArray(parameters.Select(ToNode).ToArray())
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, _walletUrl);
        request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var cookie = (await File.ReadAllTextAsync(_cookiePath)).Trim();
        request.Headers.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(cookie)));
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? answer;
        try
        {
            answer = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new BitcoinRpcException((int)response.StatusCode, text.Trim());
        }

        if (answer?["error"] is JsonObject error)
            throw new BitcoinRpcException(error["code"]?.GetValue<int>() ?? 0, error["message"]?.GetValue<string>() ?? "");

        return answer?["result"];
    }

    public async Task<int> GetBlockCountAsync() => (await CallAsync("getblockcount"))!.GetValue<int>();

    /// <summary>The confirmations of a transaction: 0 in the mempool, -1 when unknown.</summary>
    public async Task<int> ConfirmationsAsync(string txId)
    {
        try
        {
            return (await CallAsync("getrawtransaction", txId, true))?["confirmations"]?.GetValue<int>() ?? 0;
        }
        catch (BitcoinRpcException)
        {
            return -1;
        }
    }

    public async Task<string> GetRawTransactionAsync(string txId) =>
        (await CallAsync("getrawtransaction", txId))!.GetValue<string>();

    /// <summary>Whether an output is unspent, the mempool included.</summary>
    public async Task<bool> IsUnspentAsync(string txId, int vout) => await CallAsync("gettxout", txId, vout, true) is not null;

    public void Dispose() => _http.Dispose();

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        JsonNode node => node.DeepClone(),
        string s => JsonValue.Create(s),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        bool b => JsonValue.Create(b),
        decimal m => JsonValue.Create(m),
        _ => throw new ArgumentException($"Unsupported RPC parameter type {value.GetType()}")
    };
}
