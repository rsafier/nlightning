using System.Security.Cryptography;
using NBitcoin.Secp256k1;

namespace NLightning.Infrastructure.Bitcoin.P2mr;

using Crypto.Contexts;
using Crypto.P521;
using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Onchain.P2mr;

/// <summary>
/// <see cref="IP2mrSigner"/>: the sequential hybrid combiner over BIP 340 (NBitcoin.Secp256k1),
/// <see cref="P521Schnorr"/> and SHRINCS, per <c>CheckP2MRSignature</c> of the SHRINCSNET Bitcoin Core fork and its
/// reference signers <c>test_framework/p2mr.py</c>. Stateless but for the SHRINCS service's own guard; thread-safe.
/// </summary>
internal sealed class P2mrSigner : IP2mrSigner
{
    private const int SighashLen = 32;

    private readonly IShrincsService _shrincs;
    private readonly IP521SchnorrService _p521;

    public P2mrSigner(IShrincsService shrincs, IP521SchnorrService p521)
    {
        _shrincs = shrincs;
        _p521 = p521;
    }

    /// <inheritdoc/>
    public byte[] GetPublicKey(P2mrPqcSigningKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var shrincs = _shrincs.GetPublicKey(key.GetShrincsSecretKey());
        return key.KeyType switch
        {
            P2mrConstants.KeyTypeShrincs => P2mrScripts.PqcShrincsKey(shrincs),
            P2mrConstants.KeyTypeHybrid => P2mrScripts.PqcHybridKey(shrincs, _p521.GetPublicKey(key.GetP521SecretKey())),
            _ => P2mrScripts.PqcHybridSecp256K1Key(shrincs, _p521.GetPublicKey(key.GetP521SecretKey()),
                                                   Secp256K1XOnlyPubKey(key.GetSecp256K1SecretKey()))
        };
    }

    /// <inheritdoc/>
    public byte[] GetPublicKey(P2mrEccSigningKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var p521 = _p521.GetPublicKey(key.GetP521SecretKey());
        return key.GetSecp256K1SecretKey() is { } secp
                   ? P2mrScripts.EccHybridSecp256K1Key(p521, Secp256K1XOnlyPubKey(secp))
                   : p521;
    }

    /// <inheritdoc/>
    public async Task<byte[]> SignPqcAsync(P2mrPqcSigningKey key, ReadOnlyMemory<byte> sighash, byte hashType,
                                           ShrincsExhaustionPolicy exhaustionPolicy = ShrincsExhaustionPolicy.Fail,
                                           CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        CheckSighash(sighash.Span);
        if (!IsDefinedHashType(hashType) || hashType == 0)
            throw new ArgumentException("A PQC signature needs a hash type of 0x01-0x03 or 0x81-0x83",
                                        nameof(hashType));

        // Weakest first: each part signs the signature message followed by every signature byte before it. The
        // elliptic-curve parts take their auxiliary randomness from the key and the message, so the same message
        // gives the same bytes for SHRINCS to sign, and signing it again takes the same one-time counter.
        var message = sighash.ToArray();
        if (key.GetSecp256K1SecretKey() is { } secp)
            message = [.. message, .. SignSecp256K1(secp, sighash.Span, DerivedAux(secp, sighash.Span))];
        if (key.GetP521SecretKey() is { } p521)
            message = [.. message, .. _p521.Sign(p521, message, DerivedAux(p521, message))];

        var shrincs = await _shrincs.SignStatefulAsync(key.GetShrincsSecretKey(), message, ReadOnlyMemory<byte>.Empty,
                                                       exhaustionPolicy, cancellationToken).ConfigureAwait(false);
        return [.. message.AsSpan(SighashLen), .. shrincs.Signature, hashType];
    }

    /// <inheritdoc/>
    public byte[] SignPqcStateless(P2mrPqcSigningKey key, ReadOnlySpan<byte> sighash, byte hashType)
    {
        if (!IsDefinedHashType(hashType) || hashType == 0)
            throw new ArgumentException("A PQC signature needs a hash type of 0x01-0x03 or 0x81-0x83",
                                        nameof(hashType));

        var (ecc, message) = SignPqcEccParts(key, sighash, null);
        return [.. ecc, .. _shrincs.SignStateless(key.GetShrincsSecretKey(), message, default), hashType];
    }

    /// <inheritdoc/>
    public byte[] SignEcc(P2mrEccSigningKey key, ReadOnlySpan<byte> sighash, byte hashType = 0) =>
        SignEcc(key, sighash, hashType, null);

    /// <summary>
    /// <see cref="SignEcc(P2mrEccSigningKey, ReadOnlySpan{byte}, byte)"/> with the auxiliary randomness of both
    /// signatures given (32 bytes; the vectors use zeros); null means fresh randomness.
    /// </summary>
    internal byte[] SignEcc(P2mrEccSigningKey key, ReadOnlySpan<byte> sighash, byte hashType, byte[]? auxRand)
    {
        ArgumentNullException.ThrowIfNull(key);
        CheckSighash(sighash);
        if (!IsDefinedHashType(hashType))
            throw new ArgumentException("Undefined hash type", nameof(hashType));

        var secp = key.GetSecp256K1SecretKey() is { } secpKey
                       ? SignSecp256K1(secpKey, sighash, auxRand)
                       : Array.Empty<byte>();
        var p521 = _p521.Sign(key.GetP521SecretKey(), [.. sighash, .. secp], auxRand);
        return hashType == 0 ? [.. secp, .. p521] : [.. secp, .. p521, hashType];
    }

    /// <summary>
    /// The ECC parts and the message of the SHRINCS part of a PQC signature, with the auxiliary randomness given:
    /// for the vectors, which sign SHRINCS with an explicit counter.
    /// </summary>
    internal (byte[] EccSignatures, byte[] ShrincsMessage) SignPqcEccParts(P2mrPqcSigningKey key,
                                                                         ReadOnlySpan<byte> sighash, byte[]? auxRand)
    {
        ArgumentNullException.ThrowIfNull(key);
        CheckSighash(sighash);
        var message = sighash.ToArray();
        if (key.GetSecp256K1SecretKey() is { } secp)
            message = [.. message, .. SignSecp256K1(secp, sighash, auxRand)];
        if (key.GetP521SecretKey() is { } p521)
            message = [.. message, .. _p521.Sign(p521, message, auxRand)];

        return (message[SighashLen..], message);
    }

    /// <summary>
    /// Auxiliary randomness that is a secret function of the key and the message:
    /// <c>HMAC-SHA256(secret key, "nltg/p2mr/aux" || message)</c>.
    /// </summary>
    private static byte[] DerivedAux(byte[] secretKey, ReadOnlySpan<byte> message) =>
        System.Security.Cryptography.HMACSHA256.HashData(secretKey, (byte[])[.. "nltg/p2mr/aux"u8, .. message]);

    /// <inheritdoc/>
    public P2mrSpendError VerifySignature(byte leafVersion, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> signature,
                                          Func<byte, byte, byte[]?> sighash)
    {
        ArgumentNullException.ThrowIfNull(sighash);

        // The public keys of the schemes the key holds, empty for those it does not.
        ReadOnlySpan<byte> shrincsKey = default, p521Key, secpKey = default;
        byte keyVersion;
        byte hashType = 0;
        if (leafVersion == P2mrConstants.LeafVersionEcc)
        {
            if (publicKey.Length != P2mrConstants.EccKeyP521Len
             && publicKey.Length != P2mrConstants.EccKeyHybridSecp256K1Len)
                return P2mrSpendError.PubKeySize;

            var hybrid = publicKey.Length == P2mrConstants.EccKeyHybridSecp256K1Len;
            p521Key = publicKey[..P2mrConstants.P521PubKeyLen];
            if (hybrid)
                secpKey = publicKey[P2mrConstants.P521PubKeyLen..];
            keyVersion = hybrid ? P2mrConstants.EccKeyVersionHybridSecp256K1 : P2mrConstants.EccKeyVersionP521;

            // As in BIP 342, the hash type is there if the signature is one byte longer.
            var size = (hybrid ? P2mrConstants.Secp256K1SignatureLen : 0) + P2mrConstants.P521SignatureLen;
            if (signature.Length != size && signature.Length != size + 1)
                return P2mrSpendError.SignatureSize;

            if (signature.Length == size + 1)
            {
                hashType = signature[^1];
                signature = signature[..^1];
                if (hashType == 0)
                    return P2mrSpendError.HashType;
            }
        }
        else if (leafVersion == P2mrConstants.LeafVersionPqc)
        {
            if (publicKey.IsEmpty)
                return P2mrSpendError.EmptyPubKey;

            keyVersion = publicKey[0];
            var expected = keyVersion switch
            {
                P2mrConstants.KeyTypeShrincs => P2mrConstants.PqcKeyShrincsLen,
                P2mrConstants.KeyTypeHybrid => P2mrConstants.PqcKeyHybridLen,
                P2mrConstants.KeyTypeHybridSecp256K1 => P2mrConstants.PqcKeyHybridSecp256K1Len,
                _ => -1
            };
            if (publicKey.Length != expected)
                return P2mrSpendError.PubKeySize;

            shrincsKey = publicKey.Slice(1, P2mrConstants.ShrincsPubKeyLen);
            p521Key = keyVersion == P2mrConstants.KeyTypeShrincs
                          ? default
                          : publicKey.Slice(P2mrConstants.PqcKeyShrincsLen, P2mrConstants.P521PubKeyLen);
            if (keyVersion == P2mrConstants.KeyTypeHybridSecp256K1)
                secpKey = publicKey[P2mrConstants.PqcKeyHybridLen..];

            // The last byte is the hash type. It is not optional, as signatures vary in size.
            if (signature.IsEmpty)
                return P2mrSpendError.SignatureSize;

            hashType = signature[^1];
            signature = signature[..^1];
            if (hashType == 0)
                return P2mrSpendError.HashType;

            var eccSize = (secpKey.IsEmpty ? 0 : P2mrConstants.Secp256K1SignatureLen)
                        + (p521Key.IsEmpty ? 0 : P2mrConstants.P521SignatureLen);
            if (signature.Length < eccSize || !IsShrincsSignatureSize(signature.Length - eccSize))
                return P2mrSpendError.SignatureSize;
        }
        else
        {
            throw new ArgumentException("Not a P2MR leaf version with signature rules", nameof(leafVersion));
        }

        if (!IsDefinedHashType(hashType) || sighash(hashType, keyVersion) is not { Length: SighashLen } message)
            return P2mrSpendError.HashType;

        var secpSignature = signature[..(secpKey.IsEmpty ? 0 : P2mrConstants.Secp256K1SignatureLen)];
        var p521Signature = signature.Slice(secpSignature.Length, p521Key.IsEmpty ? 0 : P2mrConstants.P521SignatureLen);
        var shrincsSignature = signature[(secpSignature.Length + p521Signature.Length)..];

        // A BIP 340 signature of the signature message alone; an invalid x-only key fails it.
        if (!secpKey.IsEmpty && !VerifySecp256K1(secpKey, message, secpSignature))
            return P2mrSpendError.Secp256K1Signature;

        if (!p521Key.IsEmpty)
        {
            message = [.. message, .. secpSignature];
            if (!_p521.Verify(p521Key, message, p521Signature))
                return P2mrSpendError.P521Signature;
        }

        if (!shrincsKey.IsEmpty)
        {
            message = [.. message, .. p521Signature];
            if (!_shrincs.Verify(message, shrincsSignature, default, shrincsKey))
                return P2mrSpendError.ShrincsSignature;
        }

        return P2mrSpendError.None;
    }

    /// <summary>The hash types of BIP 341: 0x00-0x03 and 0x81-0x83.</summary>
    internal static bool IsDefinedHashType(byte hashType) => hashType <= 0x03 || hashType is >= 0x81 and <= 0x83;

    private static bool IsShrincsSignatureSize(int size) =>
        size == ShrincsConstants.StatelessSignatureLen
     || size is >= ShrincsConstants.StatefulSignatureMinLen and <= ShrincsConstants.StatefulSignatureMaxLen;

    private static void CheckSighash(ReadOnlySpan<byte> sighash)
    {
        if (sighash.Length != SighashLen)
            throw new ArgumentException("A signature message hash is 32 bytes", nameof(sighash));
    }

    private static byte[] Secp256K1XOnlyPubKey(byte[]? secretKey)
    {
        using var key = ECPrivKey.Create(secretKey, NLightningCryptoContext.Instance);
        var bytes = new byte[P2mrConstants.Secp256K1PubKeyLen];
        key.CreateXOnlyPubKey().WriteToSpan(bytes);
        return bytes;
    }

    private static byte[] SignSecp256K1(byte[] secretKey, ReadOnlySpan<byte> sighash, byte[]? auxRand)
    {
        var aux = auxRand?.ToArray() ?? RandomNumberGenerator.GetBytes(32);
        try
        {
            using var key = ECPrivKey.Create(secretKey, NLightningCryptoContext.Instance);
            var bytes = new byte[P2mrConstants.Secp256K1SignatureLen];
            key.SignBIP340(sighash, aux).WriteToSpan(bytes);
            return bytes;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aux);
        }
    }

    private static bool VerifySecp256K1(ReadOnlySpan<byte> xOnlyPubKey, ReadOnlySpan<byte> message,
                                        ReadOnlySpan<byte> signature) =>
        ECXOnlyPubKey.TryCreate(xOnlyPubKey, NLightningCryptoContext.Instance, out var key) && key is not null
     && SecpSchnorrSignature.TryCreate(signature, out var schnorr) && schnorr is not null
     && key.SigVerifyBIP340(schnorr, message);
}