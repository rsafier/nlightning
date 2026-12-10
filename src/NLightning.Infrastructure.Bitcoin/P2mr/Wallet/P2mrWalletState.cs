using System.Text.Json;
using System.Text.Json.Serialization;

namespace NLightning.Infrastructure.Bitcoin.P2mr.Wallet;

/// <summary>What a spend has revealed of an address's elliptic-curve keys.</summary>
public enum P2mrExposure
{
    /// <summary>Only hashes of the leaves are public.</summary>
    None = 0,

    /// <summary>
    /// A hybrid-leaf spend published that leaf's P-521 and secp256k1 keys. The leaf still needs its SHRINCS
    /// signature, so the output is no weaker than its SHRINCS-only leaf: recorded, not swept.
    /// </summary>
    HybridKeysRevealed = 1,

    /// <summary>
    /// An ECC-leaf spend published the keys that alone can spend every other output of the address: the rest must
    /// be swept.
    /// </summary>
    EccLeafRevealed = 2
}

/// <summary>One address the wallet handed out or found on restore. Public data only.</summary>
public sealed class P2mrWalletAddress
{
    public uint Chain { get; set; }
    public uint Index { get; set; }

    /// <summary>Whether the tree has the ECC leaf (the address differs without it).</summary>
    public bool EccLeaf { get; set; }

    public string Address { get; set; } = string.Empty;

    /// <summary>
    /// True when the counters of the address's SHRINCS keys are unknown here (a restored address, or a registration
    /// that did not finish): it is only ever signed statelessly.
    /// </summary>
    public bool StatelessOnly { get; set; } = true;

    public P2mrExposure Exposure { get; set; }
}

/// <summary>An unspent output the wallet knows.</summary>
public sealed class P2mrWalletCoin
{
    public string TxId { get; set; } = string.Empty;
    public uint Vout { get; set; }
    public long AmountSat { get; set; }
    public bool Confirmed { get; set; }
    public string Address { get; set; } = string.Empty;
}

/// <summary>A transaction the wallet signed: its bytes are kept and sent again, never rebuilt.</summary>
public sealed class P2mrWalletPendingSpend
{
    public string TxId { get; set; } = string.Empty;
    public string Hex { get; set; } = string.Empty;

    /// <summary>The outpoints it spends, as <c>txid:vout</c>.</summary>
    public List<string> Spends { get; set; } = [];
}

/// <summary>
/// The wallet's state file (<c>wallet.json</c>): addresses, the output cache and pending spends. No secret, and
/// nothing a restore from the seed cannot find again except which keys may sign statefully, which a restore
/// answers with "none below the horizon".
/// </summary>
public sealed class P2mrWalletState
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public string Hrp { get; set; } = string.Empty;
    public uint CoinType { get; set; }
    public uint Account { get; set; }
    public int GapLimit { get; set; } = P2mrWallet.DefaultGapLimit;

    /// <summary>Whether this state was made by a restore from the seed.</summary>
    public bool Restored { get; set; }

    /// <summary>Per chain, the first index whose keys were first derived here: everything below is stateless-only.</summary>
    public uint[] StatefulFrom { get; set; } = [0, 0];

    /// <summary>Per chain, the next index to hand out. Only ever raised, and saved before the address is returned.</summary>
    public uint[] Next { get; set; } = [0, 0];

    public List<P2mrWalletAddress> Addresses { get; set; } = [];
    public List<P2mrWalletCoin> Coins { get; set; } = [];
    public List<P2mrWalletPendingSpend> Pending { get; set; } = [];
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(P2mrWalletState))]
internal sealed partial class P2mrWalletJsonContext : JsonSerializerContext;

/// <summary>Reads and writes the state file atomically, owner-only.</summary>
internal static class P2mrWalletStateFile
{
    public static P2mrWalletState Load(string path)
    {
        using var stream = File.OpenRead(path);
        var state = JsonSerializer.Deserialize(stream, P2mrWalletJsonContext.Default.P2mrWalletState)
                 ?? throw new InvalidOperationException($"{path} is empty");
        if (state.Version != P2mrWalletState.CurrentVersion)
            throw new InvalidOperationException($"{path} has the unknown version {state.Version}");
        if (state.StatefulFrom.Length != 2 || state.Next.Length != 2)
            throw new InvalidOperationException($"{path} is damaged");

        return state;
    }

    public static void Save(string path, P2mrWalletState state)
    {
        var temporary = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options))
        {
            JsonSerializer.Serialize(stream, state, P2mrWalletJsonContext.Default.P2mrWalletState);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}