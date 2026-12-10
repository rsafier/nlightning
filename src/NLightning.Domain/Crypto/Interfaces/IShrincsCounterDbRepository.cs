namespace NLightning.Domain.Crypto.Interfaces;

using Models;

/// <summary>
/// The one-time counter state of SHRINCS keys in the node's database (NL-1438, tables <c>ShrincsCounters</c> and
/// <c>ShrincsCounterClaims</c>), reached through <c>IUnitOfWork.ShrincsCounterDbRepository</c>. Like the signer guard
/// and the channel key index high-water mark its writes are not staged: each one runs in a transaction of its own,
/// is checked by the node write fence before the commit, and is committed when the call returns, because a counter
/// is claimed before the signature that uses it exists.
/// </summary>
/// <remarks>
/// Every refusal is a <see cref="Exceptions.ShrincsStateException"/>; a database or fence failure is thrown as it
/// is, and the caller treats any exception as a refusal to sign. Every write refuses when its context is inside a
/// caller's transaction or has staged changes: use it from a scope of its own.
/// </remarks>
public interface IShrincsCounterDbRepository
{
    /// <summary>
    /// Stores a newly generated key with every counter unused. A key that already has a row, whatever its state, is
    /// refused: a key is registered once.
    /// </summary>
    Task RegisterAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims a counter for a message digest and commits: the counter already claimed for that digest, or else the
    /// next unused one (null when none is left below <paramref name="capacity"/>). A key without a row, with a
    /// damaged row or marked stateless-only is refused.
    /// </summary>
    Task<ulong?> ClaimAsync(ReadOnlyMemory<byte> publicKey, ulong capacity, ReadOnlyMemory<byte> messageDigest,
                            CancellationToken cancellationToken = default);

    /// <summary>The stored state of a key, or null when it has no row.</summary>
    Task<ShrincsCounterState?> GetStateAsync(ReadOnlyMemory<byte> publicKey,
                                             CancellationToken cancellationToken = default);

    /// <summary>
    /// Marks one key stateless-only, storing a row for a key that has none (an imported key). The mark is never
    /// cleared.
    /// </summary>
    Task MarkStatelessOnlyAsync(ReadOnlyMemory<byte> publicKey, string reason,
                                CancellationToken cancellationToken = default);

    /// <summary>Marks every stored key stateless-only and returns how many were newly marked.</summary>
    Task<int> MarkAllStatelessOnlyAsync(string reason, CancellationToken cancellationToken = default);

    /// <summary>How many keys may still sign statefully (a plain read: no transaction, no fence).</summary>
    Task<int> CountStatefulKeysAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Whether a channel that is not closed yet carries the data-loss flag: a peer proved that this database is
    /// older than the node's history, or the channel was restored from a backup (a plain read).
    /// </summary>
    Task<bool> HasUnresolvedDataLossAsync(CancellationToken cancellationToken = default);
}