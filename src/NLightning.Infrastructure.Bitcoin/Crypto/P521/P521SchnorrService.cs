using System.Security.Cryptography;

namespace NLightning.Infrastructure.Bitcoin.Crypto.P521;

using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;

/// <summary>
/// <see cref="IP521SchnorrService"/> over the module <see cref="P521Schnorr"/>. Stateless and thread-safe.
/// </summary>
internal sealed class P521SchnorrService : IP521SchnorrService
{
    /// <inheritdoc/>
    public byte[] GenerateSecretKey()
    {
        // 512 bits reduced into [1, n-1] through 1,024 bits of hash output: no measurable bias.
        Span<byte> seed = stackalloc byte[64];
        RandomNumberGenerator.Fill(seed);
        try
        {
            return P521Schnorr.SecretKeyFromSeed(seed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    /// <inheritdoc/>
    public byte[] GetPublicKey(ReadOnlySpan<byte> secretKey) => P521Schnorr.GetPublicKey(secretKey);

    /// <inheritdoc/>
    public byte[] Sign(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message, byte[]? auxRand = null)
    {
        if (auxRand is not null)
            return P521Schnorr.Sign(secretKey, message, auxRand);

        Span<byte> fresh = stackalloc byte[P521Constants.AuxRandLen];
        RandomNumberGenerator.Fill(fresh);
        return P521Schnorr.Sign(secretKey, message, fresh);
    }

    /// <inheritdoc/>
    public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        P521Schnorr.Verify(publicKey, message, signature);
}