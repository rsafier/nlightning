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
/// The port has no method that takes a counter: a stateful signature always claims its counter from an
/// <see cref="IShrincsCounterStore"/>, which commits it before the signature is made.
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
    /// A stateful signature: claims the key's next counter from <paramref name="counterStore"/> (committed before
    /// anything is signed), then signs with it. When the key is exhausted, <paramref name="exhaustionPolicy"/>
    /// decides between a stateless signature and a refusal.
    /// </summary>
    /// <exception cref="Exceptions.ShrincsStateException">
    /// The key is exhausted under <see cref="ShrincsExhaustionPolicy.Fail"/>, or the store failed or misbehaved.
    /// </exception>
    Task<ShrincsSignature> SignStatefulAsync(ReadOnlyMemory<byte> secretKey, ReadOnlyMemory<byte> message,
                                             ReadOnlyMemory<byte> context, IShrincsCounterStore counterStore,
                                             ShrincsExhaustionPolicy exhaustionPolicy = ShrincsExhaustionPolicy.Fail,
                                             CancellationToken cancellationToken = default);

    /// <summary>
    /// A stateless signature (5,777 bytes): needs no counter and may be repeated. With null
    /// <paramref name="optRand"/> it is deterministic.
    /// </summary>
    byte[] SignStateless(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> context,
                         byte[]? optRand = null);

    /// <summary>
    /// <c>shrincs_verify</c>: whether <paramref name="signature"/>, stateful or stateless, signs
    /// <paramref name="message"/> under <paramref name="publicKey"/> and <paramref name="context"/>. Malformed input
    /// of any size is false, never an exception.
    /// </summary>
    bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> context,
                ReadOnlySpan<byte> publicKey);
}