namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// Script templates of P2MR: the output script and the single-key leaf <c>&lt;key&gt; OP_CHECKSIG</c>, with the public
/// key encodings of both leaf versions (PQC keys are typed by their first byte, strongest scheme first; ECC keys by
/// their size).
/// </summary>
public static class P2mrScripts
{
    private const byte Op2 = 0x52;
    private const byte OpPushData1 = 0x4c;
    private const byte OpPushData2 = 0x4d;
    private const byte OpCheckSig = 0xac;

    /// <summary>The scriptPubKey <c>OP_2 OP_PUSHBYTES_32 root</c>.</summary>
    public static byte[] ScriptPubKey(ReadOnlySpan<byte> merkleRoot)
    {
        if (merkleRoot.Length != P2mrConstants.ProgramLen)
            throw new ArgumentException("A P2MR witness program is 32 bytes", nameof(merkleRoot));

        var script = new byte[P2mrConstants.ScriptPubKeyLen];
        script[0] = Op2;
        script[1] = P2mrConstants.ProgramLen;
        merkleRoot.CopyTo(script.AsSpan(2));
        return script;
    }

    /// <summary>Whether <paramref name="scriptPubKey"/> is a P2MR output, and its Merkle root.</summary>
    public static bool TryGetMerkleRoot(ReadOnlySpan<byte> scriptPubKey, out byte[] merkleRoot)
    {
        merkleRoot = [];
        if (scriptPubKey.Length != P2mrConstants.ScriptPubKeyLen || scriptPubKey[0] != Op2
                                                                 || scriptPubKey[1] != P2mrConstants.ProgramLen)
            return false;

        merkleRoot = scriptPubKey[2..].ToArray();
        return true;
    }

    /// <summary>The leaf script <c>&lt;publicKey&gt; OP_CHECKSIG</c> with a minimal push.</summary>
    public static byte[] SingleKeyScript(ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length is 0 or > P2mrConstants.MaxPqcScriptElementLen)
            throw new ArgumentException("Not a public key push", nameof(publicKey));

        var prefix = publicKey.Length switch
        {
            <= 75 => new[] { (byte)publicKey.Length },
            <= 255 => [OpPushData1, (byte)publicKey.Length],
            _ => [OpPushData2, (byte)publicKey.Length, (byte)(publicKey.Length >> 8)]
        };
        var script = new byte[prefix.Length + publicKey.Length + 1];
        prefix.CopyTo(script, 0);
        publicKey.CopyTo(script.AsSpan(prefix.Length));
        script[^1] = OpCheckSig;
        return script;
    }

    /// <summary>A PQC key of type 0x01: <c>0x01 || SHRINCS key (48)</c>.</summary>
    public static byte[] PqcShrincsKey(ReadOnlySpan<byte> shrincsPubKey) =>
        Concat(P2mrConstants.KeyTypeShrincs, Sized(shrincsPubKey, P2mrConstants.ShrincsPubKeyLen), [], []);

    /// <summary>A PQC key of type 0x03: <c>0x03 || SHRINCS key (48) || P-521 key (66)</c>.</summary>
    public static byte[] PqcHybridKey(ReadOnlySpan<byte> shrincsPubKey, ReadOnlySpan<byte> p521PubKey) =>
        Concat(P2mrConstants.KeyTypeHybrid, Sized(shrincsPubKey, P2mrConstants.ShrincsPubKeyLen),
               Sized(p521PubKey, P2mrConstants.P521PubKeyLen), []);

    /// <summary>
    /// A PQC key of type 0x07: <c>0x07 || SHRINCS key (48) || P-521 key (66) || x-only secp256k1 key (32)</c>.
    /// </summary>
    public static byte[] PqcHybridSecp256K1Key(ReadOnlySpan<byte> shrincsPubKey, ReadOnlySpan<byte> p521PubKey,
                                               ReadOnlySpan<byte> secp256K1XOnlyPubKey) =>
        Concat(P2mrConstants.KeyTypeHybridSecp256K1, Sized(shrincsPubKey, P2mrConstants.ShrincsPubKeyLen),
               Sized(p521PubKey, P2mrConstants.P521PubKeyLen),
               Sized(secp256K1XOnlyPubKey, P2mrConstants.Secp256K1PubKeyLen));

    /// <summary>An ECC key of 98 bytes: <c>P-521 key (66) || x-only secp256k1 key (32)</c>.</summary>
    public static byte[] EccHybridSecp256K1Key(ReadOnlySpan<byte> p521PubKey, ReadOnlySpan<byte> secp256K1XOnlyPubKey)
    {
        var key = new byte[P2mrConstants.EccKeyHybridSecp256K1Len];
        Sized(p521PubKey, P2mrConstants.P521PubKeyLen).CopyTo(key);
        Sized(secp256K1XOnlyPubKey, P2mrConstants.Secp256K1PubKeyLen).CopyTo(key.AsSpan(P2mrConstants.P521PubKeyLen));
        return key;
    }

    private static ReadOnlySpan<byte> Sized(ReadOnlySpan<byte> key, int length) =>
        key.Length == length ? key : throw new ArgumentException($"A key of {length} bytes is expected");

    private static byte[] Concat(byte type, ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, ReadOnlySpan<byte> c)
    {
        var key = new byte[1 + a.Length + b.Length + c.Length];
        key[0] = type;
        a.CopyTo(key.AsSpan(1));
        b.CopyTo(key.AsSpan(1 + a.Length));
        c.CopyTo(key.AsSpan(1 + a.Length + b.Length));
        return key;
    }
}