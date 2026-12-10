namespace NLightning.Domain.Crypto.Interfaces;

/// <summary>
/// The durable one-time state of stateful SHRINCS keys: for each key, which counters were handed out and for which
/// message. Signing two different messages with one key and one counter lets anyone who sees both signatures forge,
/// so the rule is the one of the channel signer guards (<c>IChannelSignerGuardStore</c>) and the channel key index
/// high-water mark (<c>IChannelKeyIndexStore</c>): <b>a counter is committed to durable storage before the
/// signature that uses it exists</b>, the mark only ever rises, and a store that cannot commit refuses.
/// </summary>
/// <remarks>
/// <para>
/// <b>Missing state is a refusal, never a fresh start.</b> A key has state only after <see cref="RegisterKeyAsync"/>,
/// which is called once, when the key is generated. A claim for a key the store does not know (a deleted, empty,
/// replaced or restored state) throws <see cref="Exceptions.ShrincsStateException"/>; the caller may then sign
/// statelessly, by an explicit choice, or not at all.
/// </para>
/// <para>
/// A claim records the digest of the message with the counter. Claiming again for the <b>same</b> digest returns the
/// same counter: stateful SHRINCS signing is deterministic, so signing the same message again gives the same
/// signature, which is what a retransmission or a rebroadcast needs. A different digest always gets a new counter.
/// </para>
/// <para>
/// A claimed counter that is never used (the signer crashed, the transaction was refused) is lost on purpose.
/// Implementations must be safe against concurrent callers and against a second process over the same storage.
/// One store is bound to a signer when it is built: a caller never chooses the store per signature.
/// </para>
/// </remarks>
public interface IShrincsCounterStore
{
    /// <summary>
    /// Records a newly generated key with every counter unused. Only for a key that has never signed.
    /// </summary>
    /// <param name="publicKey">The 48-byte SHRINCS public key, which names the state.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="Exceptions.ShrincsStateException">
    /// The key is already known, or the storage is missing or could not be written.
    /// </exception>
    Task RegisterKeyAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Claims a counter for a message and commits the claim before returning: the counter already claimed for that
    /// digest, or else the next unused one.
    /// </summary>
    /// <param name="publicKey">The 48-byte SHRINCS public key.</param>
    /// <param name="capacity">The number of stateful signatures the key has; counters are below it.</param>
    /// <param name="messageDigest">A 32-byte digest of everything the signature covers.</param>
    /// <param name="cancellationToken">Ends the wait; a claim already committed stays committed.</param>
    /// <returns>The counter, or null when every counter below <paramref name="capacity"/> is used.</returns>
    /// <exception cref="Exceptions.ShrincsStateException">
    /// The key is not registered, the state is missing or damaged, or the claim could not be committed.
    /// </exception>
    Task<ulong?> ClaimAsync(ReadOnlyMemory<byte> publicKey, ulong capacity, ReadOnlyMemory<byte> messageDigest,
                            CancellationToken cancellationToken = default);

    /// <summary>
    /// The counter a claim for a new message would return, without claiming it (for fee estimates: the signature
    /// size may depend on the counter). A hint only: another claim may come first.
    /// </summary>
    /// <exception cref="Exceptions.ShrincsStateException">The key is not registered or the state is missing.</exception>
    Task<ulong> PeekNextAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default);
}