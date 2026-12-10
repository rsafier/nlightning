using System.Text.Json.Serialization;

namespace NLightning.Pqln;

/// <summary>One HTLC of a snapshot. Parties are named "opener" and "accepter", as py-pqln names them.</summary>
internal sealed class PqlnHtlc
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("offerer")] public string Offerer { get; set; } = string.Empty;
    [JsonPropertyName("amount_msat")] public long AmountMsat { get; set; }
    [JsonPropertyName("payment_hash")] public string PaymentHash { get; set; } = string.Empty;
    [JsonPropertyName("cltv_expiry")] public int CltvExpiry { get; set; }
}

/// <summary>The balances and HTLCs that a commitment pays.</summary>
internal sealed class PqlnSnapshot
{
    [JsonPropertyName("opener_msat")] public long OpenerMsat { get; set; }
    [JsonPropertyName("accepter_msat")] public long AccepterMsat { get; set; }
    [JsonPropertyName("htlcs")] public List<PqlnHtlc> Htlcs { get; set; } = [];
    [JsonPropertyName("next_htlc_id")] public long NextHtlcId { get; set; }

    public long Balance(string party) => party == PqlnParty.Opener ? OpenerMsat : AccepterMsat;

    public void Add(string party, long msat)
    {
        if (party == PqlnParty.Opener)
            OpenerMsat += msat;
        else
            AccepterMsat += msat;
    }

    public PqlnSnapshot Clone() => new()
    {
        OpenerMsat = OpenerMsat,
        AccepterMsat = AccepterMsat,
        NextHtlcId = NextHtlcId,
        Htlcs = Htlcs.Select(h => new PqlnHtlc
        {
            Id = h.Id,
            Offerer = h.Offerer,
            AmountMsat = h.AmountMsat,
            PaymentHash = h.PaymentHash,
            CltvExpiry = h.CltvExpiry
        }).ToList()
    };
}

internal static class PqlnParty
{
    public const string Opener = "opener";
    public const string Accepter = "accepter";

    public static string Other(string party) => party == Opener ? Accepter : Opener;
}

/// <summary>Our commitment with the counterparty's signatures for it.</summary>
internal sealed class PqlnLocalCommit
{
    public long N { get; set; }
    public PqlnSnapshot Snap { get; set; } = new();
    public string Sig { get; set; } = string.Empty;
    public Dictionary<string, string> HtlcSigs { get; set; } = [];
    public string TxId { get; set; } = string.Empty;
}

/// <summary>A commitment of the counterparty that we signed.</summary>
internal sealed class PqlnRemoteCommit
{
    public long N { get; set; }
    public PqlnSnapshot Snap { get; set; } = new();
    public string RevHash { get; set; } = string.Empty;
}

/// <summary>Something to do on chain once its parent output is ripe.</summary>
internal sealed class PqlnJob
{
    public string Kind { get; set; } = string.Empty;
    public string Parent { get; set; } = string.Empty;
    public int Vout { get; set; }
    public long N { get; set; }
    public long RcN { get; set; }
    public long HtlcId { get; set; }
    public int Csv { get; set; }
    public int Cltv { get; set; }
    public bool Done { get; set; }
    public string? TxId { get; set; }
    public string? Note { get; set; }
}

internal sealed class PqlnBroadcast
{
    public string What { get; set; } = string.Empty;
    public string TxId { get; set; } = string.Empty;
    public int VSize { get; set; }
}

internal static class PqlnChannelStates
{
    public const string Opening = "OPENING";
    public const string AwaitingFunding = "AWAITING_FUNDING";
    public const string Normal = "NORMAL";
    public const string Shutdown = "SHUTDOWN";
    public const string Closing = "CLOSING";
    public const string ForceClosing = "FORCE_CLOSING";
    public const string Closed = "CLOSED";
}

/// <summary>The persisted state of one channel (one JSON file, written atomically before anything is sent).</summary>
internal sealed class PqlnChannelData
{
    public string ChannelId { get; set; } = string.Empty;
    public string PeerId { get; set; } = string.Empty;
    public bool IsOpener { get; set; }
    public int ChanIndex { get; set; }
    public string State { get; set; } = PqlnChannelStates.Opening;
    public long FundingSat { get; set; }
    public int FeeRate { get; set; }
    public long DustLimit { get; set; }

    /// <summary>The blocks we wait for our own outputs (set by the peer).</summary>
    public int LocalDelay { get; set; }

    /// <summary>The blocks the peer waits for its own outputs (set by us).</summary>
    public int RemoteDelay { get; set; }

    public int MinDepth { get; set; }
    public Dictionary<string, string> LocalKeys { get; set; } = [];
    public Dictionary<string, string> RemoteKeys { get; set; } = [];
    public Dictionary<string, string> RemoteRevHashes { get; set; } = [];
    public Dictionary<string, string> RemoteSecrets { get; set; } = [];
    public string? FundingTxId { get; set; }
    public int FundingVout { get; set; }
    public int? FundingHeight { get; set; }
    public PqlnSnapshot? Snap { get; set; }
    public PqlnLocalCommit? LocalCommit { get; set; }
    public Dictionary<string, PqlnLocalCommit> LocalHistory { get; set; } = [];
    public long LocalN { get; set; }
    public Dictionary<string, PqlnRemoteCommit> RemoteCommits { get; set; } = [];
    public string? RemoteCommitTxId { get; set; }
    public long RemoteN { get; set; }
    public bool GotReady { get; set; }
    public bool SentReady { get; set; }
    public Dictionary<string, string> Shutdown { get; set; } = [];
    public string? ClosingTxId { get; set; }
    public string? SpendingTxId { get; set; }
    public string? CloseKind { get; set; }
    public string? PenaltyTxId { get; set; }
    public Dictionary<string, string> Preimages { get; set; } = [];
    public List<PqlnJob> Jobs { get; set; } = [];
    public List<PqlnBroadcast> Broadcasts { get; set; } = [];
}

internal sealed class PqlnInvoice
{
    public string Preimage { get; set; } = string.Empty;
    public long AmountMsat { get; set; }
    public string Status { get; set; } = "unpaid";
    public bool Hold { get; set; }
    public string? HeldChannelId { get; set; }
    public long? HeldHtlcId { get; set; }
}

internal sealed class PqlnProtocolException : Exception
{
    public PqlnProtocolException(string message) : base(message)
    {
    }
}
