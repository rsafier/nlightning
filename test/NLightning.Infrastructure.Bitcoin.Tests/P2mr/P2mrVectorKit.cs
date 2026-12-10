using System.Text.Json;
using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.Tests.P2mr;

using Bitcoin.Crypto.P521;
using Bitcoin.Crypto.Shrincs;
using Bitcoin.P2mr;
using Domain.Onchain.P2mr;

/// <summary>
/// Loads the P2MR vector files (<c>Vectors/</c>, verbatim copies of the SHRINCSNET Bitcoin Core fork's test data)
/// and maps the node's script error strings to <see cref="P2mrSpendError"/>.
/// </summary>
internal static class P2mrVectorKit
{
    private static readonly Dictionary<string, JsonElement> s_files = [];
    private static readonly Lock s_lock = new();

    public static JsonElement Load(string fileName)
    {
        lock (s_lock)
        {
            if (s_files.TryGetValue(fileName, out var cached))
                return cached;

            var path = Path.Combine(AppContext.BaseDirectory, "P2mr", "Vectors", fileName);
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement.Clone();
            s_files[fileName] = root;
            return root;
        }
    }

    public static TheoryData<int> Indexes(int count)
    {
        var data = new TheoryData<int>();
        for (var i = 0; i < count; i++)
            data.Add(i);

        return data;
    }

    public static byte[] Hex(JsonElement element) => Convert.FromHexString(element.GetString()!);

    public static byte[] Hex(JsonElement parent, string name) => Hex(parent.GetProperty(name));

    /// <summary>A signer whose SHRINCS service is bound to a throwaway in-memory counter store.</summary>
    public static P2mrSigner NewSigner() => new(new ShrincsService(new InMemoryShrincsCounterStore()), new P521SchnorrService());

    public static P2mrSpendVerifier NewVerifier() => new(NewSigner());

    public static Transaction ParseTransaction(byte[] bytes) => Transaction.Load(bytes, Network.RegTest);

    /// <summary>A serialized CTxOut: 8-byte LE amount, then the scriptPubKey with its size.</summary>
    public static TxOut ParseTxOut(byte[] bytes)
    {
        var amount = BitConverter.ToInt64(bytes, 0);
        Assert.True(bytes[8] < 0xfd);
        Assert.Equal(bytes.Length, 9 + bytes[8]);
        return new TxOut(Money.Satoshis(amount), new Script(bytes[9..]));
    }

    /// <summary>The node's <c>ScriptErrorString</c> of a vector, as our error; null is no error.</summary>
    public static P2mrSpendError Error(JsonElement element) => element.ValueKind == JsonValueKind.Null
        ? P2mrSpendError.None
        : element.GetString() switch
        {
            "Invalid SHRINCS signature" => P2mrSpendError.ShrincsSignature,
            "Invalid P-521 Schnorr signature" => P2mrSpendError.P521Signature,
            "Invalid secp256k1 Schnorr signature of a P2MR hybrid key" => P2mrSpendError.Secp256K1Signature,
            "Invalid Schnorr signature hash type" => P2mrSpendError.HashType,
            "Invalid signature size for the type of the public key" => P2mrSpendError.SignatureSize,
            "Public key of a known type has the wrong size" => P2mrSpendError.PubKeySize,
            "Public key version reserved for soft-fork upgrades" => P2mrSpendError.DiscourageUpgradablePubKeyType,
            "Empty public key in tapscript" => P2mrSpendError.EmptyPubKey,
            "Push value size limit exceeded" => P2mrSpendError.PushSize,
            "OP_CHECKMULTISIG(VERIFY) is not available in tapscript" => P2mrSpendError.CheckMultisig,
            "OP_SUCCESSx reserved for soft-fork upgrades" => P2mrSpendError.DiscourageOpSuccess,
            "Taproot version reserved for soft-fork upgrades" => P2mrSpendError.DiscourageUpgradableLeafVersion,
            "The lowest bit of the first byte of a P2MR control block must be set" => P2mrSpendError.ControlBit,
            "Witness program hash mismatch" => P2mrSpendError.WitnessProgramMismatch,
            "Invalid Taproot control block size" => P2mrSpendError.ControlBlockSize,
            "Script evaluated without error but finished with a false/empty top stack element" =>
                P2mrSpendError.EvalFalse,
            var other => throw new InvalidOperationException($"Unmapped script error: {other}")
        };
}