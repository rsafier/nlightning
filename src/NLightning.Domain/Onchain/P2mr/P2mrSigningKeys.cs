namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// The secret keys behind one public key of the PQC leaf version (0xc2). The type says which schemes sign:
/// 0x01 SHRINCS, 0x03 SHRINCS + P-521, 0x07 SHRINCS + P-521 + secp256k1.
/// </summary>
/// <param name="KeyType">0x01, 0x03 or 0x07: also the <c>key_version</c> of the signature message.</param>
/// <param name="ShrincsSecretKey">The 82-byte SHRINCS secret key.</param>
/// <param name="P521SecretKey">The 66-byte P-521 secret key, for types 0x03 and 0x07.</param>
/// <param name="Secp256K1SecretKey">The 32-byte secp256k1 secret key, for type 0x07.</param>
public sealed record P2mrPqcSigningKey(byte KeyType, byte[] ShrincsSecretKey, byte[]? P521SecretKey = null,
                                       byte[]? Secp256K1SecretKey = null)
{
    /// <summary>Never the key material.</summary>
    public override string ToString() => $"P2mrPqcSigningKey(type 0x{KeyType:x2})";
}

/// <summary>
/// The secret keys behind one public key of the ECC leaf version (0xc4): a 66-byte P-521 key, or with a secp256k1
/// key the 98-byte hybrid.
/// </summary>
/// <param name="P521SecretKey">The 66-byte P-521 secret key.</param>
/// <param name="Secp256K1SecretKey">The 32-byte secp256k1 secret key of a hybrid key; null for a P-521 key.</param>
public sealed record P2mrEccSigningKey(byte[] P521SecretKey, byte[]? Secp256K1SecretKey = null)
{
    /// <summary><c>key_version</c> of the signature message: 0x00 for P-521, 0x06 for the hybrid.</summary>
    public byte KeyVersion => Secp256K1SecretKey is null
                                  ? P2mrConstants.EccKeyVersionP521
                                  : P2mrConstants.EccKeyVersionHybridSecp256K1;

    /// <summary>Never the key material.</summary>
    public override string ToString() => $"P2mrEccSigningKey(key_version 0x{KeyVersion:x2})";
}