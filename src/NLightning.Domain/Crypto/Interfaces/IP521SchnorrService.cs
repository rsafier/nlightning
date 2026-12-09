namespace NLightning.Domain.Crypto.Interfaces;

/// <summary>
/// Schnorr signatures over NIST P-521 (secp521r1): BIP 340 carried over with SHA-512 tagged hashes, as the
/// experimental P2MR soft fork of SHRINCSNET defines them (<c>doc/p2mr-pqc.md</c> of its Bitcoin Core fork).
/// Numbers are 66 bytes, big-endian; a public key is the X coordinate of the point with an even Y coordinate.
/// Implemented in Infrastructure.Bitcoin (NL-1431). EXPERIMENTAL and unreviewed.
/// </summary>
public interface IP521SchnorrService
{
    /// <summary>A new 66-byte secret key from the system's secure random source.</summary>
    byte[] GenerateSecretKey();

    /// <summary>The 66-byte x-only public key of a 66-byte secret key.</summary>
    /// <exception cref="ArgumentException">The secret key is not 66 bytes or not in [1, n-1].</exception>
    byte[] GetPublicKey(ReadOnlySpan<byte> secretKey);

    /// <summary>
    /// Signs <paramref name="message"/> (any length). The nonce is derived from the secret key, the message and
    /// <paramref name="auxRand"/> (32 bytes; fresh randomness when null), and the signature is verified before it is
    /// returned.
    /// </summary>
    /// <returns>The 132-byte signature <c>r || s</c>.</returns>
    byte[] Sign(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message, byte[]? auxRand = null);

    /// <summary>
    /// Whether <paramref name="signature"/> signs <paramref name="message"/> under <paramref name="publicKey"/>.
    /// Malformed input of any size is false, never an exception.
    /// </summary>
    bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature);
}