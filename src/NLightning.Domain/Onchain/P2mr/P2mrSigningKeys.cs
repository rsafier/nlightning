namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// The secret keys behind one public key of the PQC leaf version (0xc2). The type says which schemes sign:
/// 0x01 SHRINCS, 0x03 SHRINCS + P-521, 0x07 SHRINCS + P-521 + secp256k1.
/// </summary>
/// <remarks>
/// A class with methods, not a record with properties: a structured logger that destructures an object reads its
/// properties, and <see cref="ToString"/> never shows key material.
/// </remarks>
public sealed class P2mrPqcSigningKey
{
    private readonly byte[] _shrincsSecretKey;
    private readonly byte[]? _p521SecretKey;
    private readonly byte[]? _secp256K1SecretKey;

    /// <param name="keyType">0x01, 0x03 or 0x07: also the <c>key_version</c> of the signature message.</param>
    /// <param name="shrincsSecretKey">The 82-byte SHRINCS secret key.</param>
    /// <param name="p521SecretKey">The 66-byte P-521 secret key, for types 0x03 and 0x07.</param>
    /// <param name="secp256K1SecretKey">The 32-byte secp256k1 secret key, for type 0x07.</param>
    public P2mrPqcSigningKey(byte keyType, byte[] shrincsSecretKey, byte[]? p521SecretKey = null,
                             byte[]? secp256K1SecretKey = null)
    {
        ArgumentNullException.ThrowIfNull(shrincsSecretKey);
        var valid = keyType switch
        {
            P2mrConstants.KeyTypeShrincs => p521SecretKey is null && secp256K1SecretKey is null,
            P2mrConstants.KeyTypeHybrid => p521SecretKey is not null && secp256K1SecretKey is null,
            P2mrConstants.KeyTypeHybridSecp256K1 => p521SecretKey is not null && secp256K1SecretKey is not null,
            _ => false
        };
        if (!valid)
            throw new ArgumentException("The secret keys do not match the PQC key type", nameof(keyType));

        KeyType = keyType;
        _shrincsSecretKey = shrincsSecretKey;
        _p521SecretKey = p521SecretKey;
        _secp256K1SecretKey = secp256K1SecretKey;
    }

    /// <summary>0x01, 0x03 or 0x07.</summary>
    public byte KeyType { get; }

    public byte[] GetShrincsSecretKey() => _shrincsSecretKey;

    /// <summary>Null for type 0x01.</summary>
    public byte[]? GetP521SecretKey() => _p521SecretKey;

    /// <summary>Null unless the type is 0x07.</summary>
    public byte[]? GetSecp256K1SecretKey() => _secp256K1SecretKey;

    /// <summary>Never the key material.</summary>
    public override string ToString() => $"P2mrPqcSigningKey(type 0x{KeyType:x2})";
}

/// <summary>
/// The secret keys behind one public key of the ECC leaf version (0xc4): a 66-byte P-521 key, or with a secp256k1
/// key the 98-byte hybrid. A class with methods for the reason given on <see cref="P2mrPqcSigningKey"/>.
/// </summary>
public sealed class P2mrEccSigningKey
{
    private readonly byte[] _p521SecretKey;
    private readonly byte[]? _secp256K1SecretKey;

    /// <param name="p521SecretKey">The 66-byte P-521 secret key.</param>
    /// <param name="secp256K1SecretKey">The 32-byte secp256k1 secret key of a hybrid key; null for a P-521 key.</param>
    public P2mrEccSigningKey(byte[] p521SecretKey, byte[]? secp256K1SecretKey = null)
    {
        ArgumentNullException.ThrowIfNull(p521SecretKey);
        _p521SecretKey = p521SecretKey;
        _secp256K1SecretKey = secp256K1SecretKey;
    }

    /// <summary><c>key_version</c> of the signature message: 0x00 for P-521, 0x06 for the hybrid.</summary>
    public byte KeyVersion => _secp256K1SecretKey is null
                                  ? P2mrConstants.EccKeyVersionP521
                                  : P2mrConstants.EccKeyVersionHybridSecp256K1;

    public byte[] GetP521SecretKey() => _p521SecretKey;

    /// <summary>Null for a 66-byte P-521 key.</summary>
    public byte[]? GetSecp256K1SecretKey() => _secp256K1SecretKey;

    /// <summary>Never the key material.</summary>
    public override string ToString() => $"P2mrEccSigningKey(key_version 0x{KeyVersion:x2})";
}