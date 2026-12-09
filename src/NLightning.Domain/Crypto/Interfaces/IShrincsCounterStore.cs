namespace NLightning.Domain.Crypto.Interfaces;

/// <summary>
/// The durable one-time state of stateful SHRINCS keys: for each key, the next counter that has never been handed
/// out. Signing two different messages with one key and one counter lets anyone who sees both signatures forge, so
/// the rule is the one of the channel signer guards (<c>IChannelSignerGuardStore</c>) and the channel key index
/// high-water mark (<c>IChannelKeyIndexStore</c>): <b>a counter is committed to durable storage before the
/// signature that uses it exists</b>, the mark only ever rises, and a store that cannot commit refuses.
/// </summary>
/// <remarks>
/// <para>
/// A claimed counter that is never used (the signer crashed, the transaction was abandoned) is lost on purpose.
/// Implementations must be safe against concurrent callers and against a second process over the same storage: two
/// claims never return the same counter for one key.
/// </para>
/// <para>
/// A store restored from a backup, or one that cannot tell whether its state is current, must not hand out
/// counters: it reports the key as exhausted (null), and the signer falls back to the stateless path or refuses.
/// </para>
/// </remarks>
public interface IShrincsCounterStore
{
    /// <summary>
    /// Claims the next unused counter of the key and commits the claim before returning.
    /// </summary>
    /// <param name="publicKey">The 48-byte SHRINCS public key, which names the state.</param>
    /// <param name="capacity">The number of stateful signatures the key has; counters are below it.</param>
    /// <param name="cancellationToken">Ends the wait; a claim already committed stays committed.</param>
    /// <returns>The claimed counter, or null when every counter below <paramref name="capacity"/> is used.</returns>
    /// <exception cref="Exceptions.ShrincsStateException">The claim could not be committed.</exception>
    Task<ulong?> ClaimNextAsync(ReadOnlyMemory<byte> publicKey, ulong capacity,
                                CancellationToken cancellationToken = default);

    /// <summary>
    /// The counter the next claim would return, without claiming it (for fee estimates: the signature size depends
    /// on the counter). It is a hint only: another claim may come first.
    /// </summary>
    Task<ulong> PeekNextAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default);
}