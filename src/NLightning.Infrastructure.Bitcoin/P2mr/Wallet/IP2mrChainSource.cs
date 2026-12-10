namespace NLightning.Infrastructure.Bitcoin.P2mr.Wallet;

/// <summary>An unspent output a chain source reports for an address.</summary>
public sealed record P2mrChainCoin(string TxId, uint Vout, long AmountSat, bool Confirmed);

/// <summary>
/// What a chain source knows of an address's past: whether any transaction ever paid or spent it, and which keys
/// its spends revealed.
/// </summary>
public sealed record P2mrAddressHistory(bool HasHistory, P2mrExposure Exposure);

/// <summary>
/// The wallet's view of the chain (an Esplora index in the tool, a fake in tests). Everything it answers is
/// untrusted: a wrong answer can cost fees, counters or privacy, and a source that hides an address's history from a
/// restore can make the wallet sign statefully with keys that signed before, so restore only against a source you
/// run or trust (plan section 12).
/// </summary>
public interface IP2mrChainSource
{
    Task<P2mrAddressHistory> GetHistoryAsync(string address, byte[] scriptPubKey, CancellationToken cancellationToken);

    /// <summary>The unspent outputs of an address, mempool included, each checked against its transaction.</summary>
    Task<IReadOnlyList<P2mrChainCoin>> GetUnspentAsync(string address, byte[] scriptPubKey,
                                                       CancellationToken cancellationToken);

    /// <summary>Sends a transaction. Throws when the network refuses it.</summary>
    Task BroadcastAsync(byte[] transaction, CancellationToken cancellationToken);
}