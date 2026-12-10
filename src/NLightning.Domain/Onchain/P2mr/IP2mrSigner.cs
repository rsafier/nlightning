namespace NLightning.Domain.Onchain.P2mr;

using Crypto.Models;

/// <summary>
/// Signatures for the public keys of P2MR leaves: the sequential hybrid combiner of the SHRINCSNET soft fork. The
/// signatures of a key's schemes go weakest first (secp256k1, P-521, SHRINCS), and each signs the signature
/// message followed by every signature byte before it, so replacing the signature of a weaker scheme takes the keys
/// of all the stronger ones. Implemented in Infrastructure.Bitcoin (NL-1431, NL-1432). EXPERIMENTAL.
/// </summary>
public interface IP2mrSigner
{
    /// <summary>The public key as a PQC leaf script pushes it: type byte, then the keys strongest first.</summary>
    byte[] GetPublicKey(P2mrPqcSigningKey key);

    /// <summary>The public key as an ECC leaf script pushes it: 66 or 98 bytes.</summary>
    byte[] GetPublicKey(P2mrEccSigningKey key);

    /// <summary>
    /// A signature for a PQC key over <paramref name="sighash"/> (the P2MR signature message with
    /// <c>key_version</c> = the key type): <c>[BIP340] [P521] SHRINCS hash_type</c>. The SHRINCS part is stateful:
    /// its counter is claimed in the counter store bound to the SHRINCS service, committed before the SHRINCS
    /// signature is made. The elliptic-curve parts are derived from the keys and the signature message alone, so
    /// signing the same message again gives the same signature and takes no new counter.
    /// </summary>
    /// <param name="hashType">Mandatory and not 0x00 in this leaf version (0x01-0x03, 0x81-0x83).</param>
    Task<byte[]> SignPqcAsync(P2mrPqcSigningKey key, ReadOnlyMemory<byte> sighash, byte hashType,
                              ShrincsExhaustionPolicy exhaustionPolicy = ShrincsExhaustionPolicy.Fail,
                              CancellationToken cancellationToken = default);

    /// <summary>
    /// A signature for a PQC key whose SHRINCS part is <b>stateless</b> (5,777 bytes): it touches no counter and no
    /// counter store. The explicit choice for a key whose one-time state is used up, lost or in doubt.
    /// </summary>
    byte[] SignPqcStateless(P2mrPqcSigningKey key, ReadOnlySpan<byte> sighash, byte hashType);

    /// <summary>
    /// A signature for an ECC key over <paramref name="sighash"/> (<c>key_version</c>
    /// <see cref="P2mrEccSigningKey.KeyVersion"/>): <c>[BIP340] P521 [hash_type]</c>, the hash type byte left out for
    /// 0x00 (SIGHASH_DEFAULT).
    /// </summary>
    byte[] SignEcc(P2mrEccSigningKey key, ReadOnlySpan<byte> sighash, byte hashType = 0);

    /// <summary>
    /// Checks one signature of a P2MR leaf as consensus does (<c>CheckP2MRSignature</c>): sizes, hash type, then the
    /// signatures weakest first. The caller has classified the key (known type, right size) and excluded the empty
    /// signature.
    /// </summary>
    /// <param name="leafVersion">0xc2 or 0xc4.</param>
    /// <param name="publicKey">The key as pushed by the script.</param>
    /// <param name="signature">The signature as on the witness stack.</param>
    /// <param name="sighash">
    /// The signature message for a hash type and a <c>key_version</c>; null when it does not exist (an undefined
    /// hash type, or SIGHASH_SINGLE without a matching output).
    /// </param>
    P2mrSpendError VerifySignature(byte leafVersion, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature,
                                   Func<byte, byte, byte[]?> sighash);
}