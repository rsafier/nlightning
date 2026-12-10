namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// Consensus constants of Pay-to-Merkle-Root (P2MR, BIP 360) with the SHRINCS and P-521 leaf versions, as the
/// SHRINCSNET prototype soft fork defines them (<c>doc/p2mr-pqc.md</c> of <c>shrincsnet/bitcoin-dev</c> at commit
/// <c>d8b784533619</c>; NL-1430, <c>docs/agents/P2MR_PQC_PLAN.md</c>). EXPERIMENTAL: a test-network prototype.
/// </summary>
public static class P2mrConstants
{
    /// <summary>The witness version of a P2MR output (<c>OP_2</c>).</summary>
    public const byte WitnessVersion = 2;

    /// <summary>The witness program: the Merkle root of the script tree.</summary>
    public const int ProgramLen = 32;

    /// <summary>The scriptPubKey: <c>OP_2 OP_PUSHBYTES_32 root</c>.</summary>
    public const int ScriptPubKeyLen = 2 + ProgramLen;

    /// <summary>The PQC leaf version: tapscript whose keys are SHRINCS or hybrids with SHRINCS.</summary>
    public const byte LeafVersionPqc = 0xc2;

    /// <summary>The ECC leaf version: tapscript whose keys are P-521 or P-521 + secp256k1. Ends at the Tripwire.</summary>
    public const byte LeafVersionEcc = 0xc4;

    /// <summary>The bits of the control block's first byte that hold the leaf version.</summary>
    public const byte LeafVersionMask = 0xfe;

    /// <summary>The size of one Merkle branch node of a control block.</summary>
    public const int ControlNodeLen = 32;

    /// <summary>The largest Merkle branch of a control block.</summary>
    public const int ControlMaxNodes = 128;

    /// <summary>PQC key type: SHRINCS alone (49-byte key, <c>key_version</c> 0x01).</summary>
    public const byte KeyTypeShrincs = 0x01;

    /// <summary>PQC key type: SHRINCS + P-521 (115-byte key, <c>key_version</c> 0x03).</summary>
    public const byte KeyTypeHybrid = 0x03;

    /// <summary>PQC key type: SHRINCS + P-521 + secp256k1 (147-byte key, <c>key_version</c> 0x07).</summary>
    public const byte KeyTypeHybridSecp256K1 = 0x07;

    /// <summary><c>key_version</c> of a 66-byte P-521 key of the ECC leaf version.</summary>
    public const byte EccKeyVersionP521 = 0x00;

    /// <summary><c>key_version</c> of a 98-byte P-521 + secp256k1 key of the ECC leaf version.</summary>
    public const byte EccKeyVersionHybridSecp256K1 = 0x06;

    public const int ShrincsPubKeyLen = 48;
    public const int P521PubKeyLen = 66;
    public const int Secp256K1PubKeyLen = 32;
    public const int P521SignatureLen = 132;
    public const int Secp256K1SignatureLen = 64;

    public const int PqcKeyShrincsLen = 1 + ShrincsPubKeyLen;
    public const int PqcKeyHybridLen = PqcKeyShrincsLen + P521PubKeyLen;
    public const int PqcKeyHybridSecp256K1Len = PqcKeyHybridLen + Secp256K1PubKeyLen;
    public const int EccKeyP521Len = P521PubKeyLen;
    public const int EccKeyHybridSecp256K1Len = P521PubKeyLen + Secp256K1PubKeyLen;

    /// <summary>The largest stack element and push of the PQC leaf version (520 in the ECC one).</summary>
    public const int MaxPqcScriptElementLen = 6000;

    /// <summary>The largest stack element and push of the ECC leaf version, as in tapscript.</summary>
    public const int MaxEccScriptElementLen = 520;

    /// <summary>The first byte of an annex, the last witness element when there are three or more.</summary>
    public const byte AnnexTag = 0x50;

    /// <summary>
    /// The Tripwire key: an x-only P-521 key with no known secret key, the first
    /// <c>SHA512("P2MR/Tripwire/P-521" || i)</c> that is on the curve (<c>i = 0</c>). Once an output of the Tripwire
    /// script (two ECC leaves <c>K OP_CHECKSIG</c>) is spent in a block, every later spend through the ECC leaf
    /// version is invalid.
    /// </summary>
    public const string TripwireKeyHex =
        "0000bfe86a12f143db5220fa5bd86835014a0e76e7cfa755febe50605ecd89c1b2"
      + "5cec53c71b436fe869b5f23ef380e0b85791fde78ff190f76f9341a05414474ad8";
}