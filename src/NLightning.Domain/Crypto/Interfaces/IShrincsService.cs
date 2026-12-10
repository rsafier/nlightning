namespace NLightning.Domain.Crypto.Interfaces;

using Models;

/// <summary>
/// SHRINCS, the hash-based post-quantum signature scheme of the experimental P2MR soft fork (SHRINCSNET), per the
/// draft <c>SHRINCS/shrincs-bip</c> at commit <c>f6ec72bce483</c>: one 48-byte public key commits to a compact
/// stateful path (FXMSS over WOTS+C, 548 bytes and up) and a stateless fallback (an SLH-DSA variant, 5,777 bytes).
/// Implemented in Infrastructure.Bitcoin (NL-1432). EXPERIMENTAL: the scheme is a draft without a published
/// security proof and this code is unreviewed; never use it for funds of value.
/// </summary>
/// <remarks>
/// The port has no method that takes a counter or a counter store: one <see cref="IShrincsCounterStore"/> is bound
/// to the service when it is built, and a stateful signature always claims its counter there, committed before the
/// signature is made. Every argument is validated before the claim, so a refused call spends no one-time key.
/// </remarks>
public interface IShrincsService
{
    /// <summary>
    /// <c>shrincs_keygen</c>: the 82-byte secret key and the 48-byte public key of a seed and a tree structure.
    /// </summary>
    /// <param name="seed">48 bytes from a cryptographically secure random source.</param>
    /// <param name="structure">The stateful tree. Key generation computes every one of its leaves.</param>
    /// <exception cref="ArgumentException">The seed has the wrong size or the tree is larger than allowed.</exception>
    (byte[] SecretKey, byte[] PublicKey) GenerateKey(ReadOnlySpan<byte> seed, ShrincsStructure structure);

    /// <summary>The 48-byte public key stored in an 82-byte secret key.</summary>
    byte[] GetPublicKey(ReadOnlySpan<byte> secretKey);

    /// <summary>The stateful tree structure stored in an 82-byte secret key.</summary>
    ShrincsStructure GetStructure(ReadOnlySpan<byte> secretKey);

    /// <summary>
    /// Records a newly generated key in the bound counter store with every one-time counter unused. Call it once,
    /// right after <see cref="GenerateKey"/>; a key that was never registered cannot sign statefully.
    /// </summary>
    /// <exception cref="Exceptions.ShrincsStateException">The key is already known or the store refused.</exception>
    Task RegisterKeyAsync(ReadOnlyMemory<byte> secretKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// The counter the next stateful signature of a new message would use (a hint for fee estimates).
    /// </summary>
    /// <exception cref="Exceptions.ShrincsStateException">The key has no state in the bound store.</exception>
    Task<ulong> PeekNextCounterAsync(ReadOnlyMemory<byte> secretKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// A stateful signature: claims a counter for this message in the bound store (committed before anything is
    /// signed), then signs with it. Signing the same message and context again returns the same signature with the
    /// same counter. When the key is exhausted, <paramref name="exhaustionPolicy"/> decides between a stateless
    /// signature and a refusal; a key without state in the store is always a refusal.
    /// </summary>
    /// <exception cref="Exceptions.ShrincsStateException">
    /// The key is exhausted under <see cref="ShrincsExhaustionPolicy.Fail"/>, has no state, or the store failed.
    /// </exception>
    Task<ShrincsSignature> SignStatefulAsync(ReadOnlyMemory<byte> secretKey, ReadOnlyMemory<byte> message,
                                             ReadOnlyMemory<byte> context,
                                             ShrincsExhaustionPolicy exhaustionPolicy = ShrincsExhaustionPolicy.Fail,
                                             CancellationToken cancellationToken = default);

    /// <summary>
    /// A stateless signature (5,777 bytes): needs no counter and may be repeated. It is randomized: with null
    /// <paramref name="optRand"/> 16 fresh random bytes are used.
    /// </summary>
    byte[] SignStateless(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> context,
                         byte[]? optRand = null);

    /// <summary>
    /// The deterministic stateless signature of the specification (<c>opt_rand = None</c>): for test vectors.
    /// </summary>
    byte[] SignStatelessDeterministic(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message,
                                      ReadOnlySpan<byte> context);

    /// <summary>
    /// <c>shrincs_verify</c>: whether <paramref name="signature"/>, stateful or stateless, signs
    /// <paramref name="message"/> under <paramref name="publicKey"/> and <paramref name="context"/>. Malformed input
    /// of any size is false, never an exception.
    /// </summary>
    bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> context,
                ReadOnlySpan<byte> publicKey);
}