namespace NLightning.Domain.Crypto.Interfaces;

using Models;

/// <summary>
/// What a restore does to the one-time state of SHRINCS keys (NL-1438): counters must never come back from a
/// backup, so whatever brings back keys with an unknown signing history, or shows that the database is older than
/// the node's real history, marks the affected keys <b>stateless-only</b>. A marked key is refused by
/// <see cref="IShrincsCounterStore"/> for ever; it signs only through the explicit stateless calls
/// (<see cref="IShrincsService.SignStateless"/>).
/// </summary>
/// <remarks>
/// The marks are written under the node write fence and committed when a call returns. They are never cleared: no
/// method lowers a mark or re-registers a marked key.
/// </remarks>
public interface IShrincsRestoreGuard
{
    /// <summary>
    /// Marks every key the store knows stateless-only: the database may be older than the signatures the node made
    /// (a channel backup restore, a backup or a peer holding channels the database lacks, a peer proving data loss).
    /// </summary>
    /// <param name="reason">What found it, for the operator (stored with the mark).</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>How many keys were newly marked.</returns>
    Task<int> MarkAllStatelessOnlyAsync(string reason, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a key whose signing history is unknown (an imported or re-derived key, a key of a restored channel)
    /// as stateless-only, whether the store knew it or not. Use this, never
    /// <see cref="IShrincsCounterStore.RegisterKeyAsync"/>, for any key that was not generated just now.
    /// </summary>
    Task ImportStatelessOnlyAsync(ReadOnlyMemory<byte> publicKey, string reason,
                                  CancellationToken cancellationToken = default);

    /// <summary>The stored state of a key, or null when the store does not know it.</summary>
    Task<ShrincsCounterState?> GetStateAsync(ReadOnlyMemory<byte> publicKey,
                                             CancellationToken cancellationToken = default);
}